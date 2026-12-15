"""Builds 2-import.sql: legacy swstore supplier history -> XtraPOS_Central purchase tables.
Usage: python3 make-import.py <output of 1-extract.sql run on central (XtraBridge text result)> [out.sql]
The supplier key is PurchaseRules.SupplierKey (ArabicSearchNormalizer.NormalizeLoose + upper). Allocations of each legacy
payment: first the invoices it names, then oldest unpaid invoices of the same supplier (FIFO)."""
import os, sys, re, collections
HERE=os.path.dirname(os.path.abspath(__file__)); ROOT=os.path.abspath(os.path.join(HERE,'..','..','..'))
OUT=sys.argv[2] if len(sys.argv)>2 else os.path.join(HERE,'2-import.sql')
import unicodedata
from decimal import Decimal as D
SRC=sys.argv[1] if len(sys.argv)>1 else 'si-q4.txt'
def sections():
    secs={}; cur=None; hdr=None
    for line in open(SRC,encoding='utf-8'):
        line=line.rstrip('\n')
        m=re.match(r'### RESULT (\d+)',line)
        if m: cur=int(m.group(1)); secs[cur]=[]; hdr=None; continue
        if cur is None or line=='' or line.startswith('--') or line.startswith('=='): 
            if line=='' : pass
            continue
        if hdr is None: hdr=line.split('\t'); continue
        secs[cur].append(dict(zip(hdr,line.split('\t'))))
    return secs
def strict(v):
    if not v or not v.strip(): return ''
    out=[]
    for ch in v.strip():
        if ch=='ـ': continue
        if unicodedata.category(ch)=='Mn': continue
        ch={'أ':'ا','إ':'ا','آ':'ا','ٱ':'ا','ى':'ي','ی':'ي','ک':'ك'}.get(ch,ch)
        if '٠'<=ch<='٩': ch=chr(ord('0')+ord(ch)-ord('٠'))
        elif '۰'<=ch<='۹': ch=chr(ord('0')+ord(ch)-ord('۰'))
        if ch.isspace():
            if out and out[-1]!=' ': out.append(' ')
            continue
        out.append(ch)
    return ''.join(out).strip()
def loose(v):
    s=strict(v)
    if not s: return ''
    return ' '.join((w[:-1]+'ه') if w and w[-1] in 'ةه' else w for w in s.split(' '))
def clean(v): return ' '.join((v or '').split())
def key(v): return loose(clean(v)).upper()

s=sections(); P,I,V,S,L=s[1],s[2],s[3],s[4],s[5]
ok=lambda r: r['TransactionAmount']!='NULL' and r['ProviderName']!='NULL'
print('dropped',[r['Serial'] for r in P+I if not ok(r)])
P=[r for r in P if ok(r)]; I=[r for r in I if ok(r)]
BUS='422CDA3A-498B-4EAE-9EDA-1DB23E399AE1'; BR='78E49B74-00F6-F111-B965-8851FB5E3DDC'
def g(prefix,n,mid=0): return f'{prefix}-{mid:04d}-4000-8000-{int(n):012d}'
def q(v): return "N'"+str(v).replace("'","''")+"'"
# ---- supplier names
newname={}
for r in S: newname.setdefault(key(r['SupplierName']),clean(r['SupplierName']))
for r in L: newname[key(r['SupplierName'])]=clean(r['SupplierName'])  # ledger spelling wins
raw=collections.defaultdict(collections.Counter)
for r in P+I: raw[key(r['ProviderName'])][clean(r['ProviderName'])]+=1
for r in V:
    if clean(r['p']): raw[key(r['p'])][clean(r['p'])]+=1
rawnames=set(r['ProviderName'] for r in P+I)|set(r['p'] for r in V if clean(r['p']))
# Owner decision 2026-12-15 («ادمج الاسماء المتشابهة»): these legacy suppliers are the same as these new-system ones.
ALIASES={key('محمد نمر الغول'): 'محمد الغول دخان', key('فحم ابو اسلام'): 'فحم العلي ابو اسلام'}
# Owner decision 2026-12-15 («ابق على نسخة الجديد واحذف القديم»): legacy invoices entered again in the new system; not imported.
SKIP_INVOICES={'29201'}
mapping={'غير محدد':('غير محدد',key('غير محدد'))}
for rn in rawnames:
    k=key(rn)
    if not k: continue
    if k in ALIASES:
        mapping[rn]=(ALIASES[k], key(ALIASES[k])); continue
    mapping[rn]=(newname.get(k) or raw[k].most_common(1)[0][0], k)
matched=sorted({v[0] for v in mapping.values() if v[1] in newname})
# ---- invoices
Iby=collections.defaultdict(list)
for r in I: Iby[r['inv']].append(r)
I=[r for r in I if r['inv'] not in SKIP_INVOICES]
Iby={k:v for k,v in Iby.items() if k not in SKIP_INVOICES}
imp={r['InvoiceNumber']:r for r in V if (r['a']=='1' or r['InvoiceNumber'] in Iby) and r['InvoiceNumber'] not in SKIP_INVOICES}
def inv_key(n):
    r=imp[n]; nm=r['p'] if clean(r['p']) else (Iby[n][0]['ProviderName'] if Iby.get(n) else '')
    return key(nm)
# ledger totals per imported invoice
total=collections.defaultdict(D); idate={}
for r in I:
    n=r['inv']
    if n in imp:
        total[n]+=D(r['TransactionAmount']); idate[n]=r['td']
for n,r in imp.items():
    if r['d']!='NULL': idate[n]=r['d']
rem={n:t for n,t in total.items() if t>0}
bykey=collections.defaultdict(list)
for n in rem: bykey[inv_key(n)].append(n)
for k in bykey: bykey[k].sort(key=lambda n:(idate.get(n,''),int(n)))
# ---- payments
pays=[r for r in P if D(r['TransactionAmount'])<0]
def pdate(r): return r['rd'] if r['rd']!='NULL' else r['td']
pays.sort(key=lambda r:(pdate(r),int(r['Serial'])))
alloc=collections.defaultdict(lambda: collections.defaultdict(D)); left={}
for r in pays:
    k=key(r['ProviderName']); a=-D(r['TransactionAmount'])
    for num in re.findall(r'\d+',r['cov']):
        if a<=0: break
        if num in rem and rem[num]>0 and inv_key(num)==k:
            x=min(a,rem[num]); alloc[r['Serial']][num]+=x; rem[num]-=x; a-=x
    left[r['Serial']]=a
fifo=D(0)
for r in pays:
    a=left[r['Serial']]; k=key(r['ProviderName'])
    if a<=0: continue
    for num in bykey.get(k,[]):
        if a<=0: break
        if rem[num]>0:
            x=min(a,rem[num]); alloc[r['Serial']][num]+=x; rem[num]-=x; a-=x; fifo+=x
    left[r['Serial']]=a
allocrows=[(ser,num,amt) for ser,d in alloc.items() for num,amt in d.items() if amt>0]
stats=dict(suppliers=len({v[1] for v in mapping.values()}),matched=len(matched),invoices=len(imp),payments=len(pays),
  allocations=len(allocrows),allocated=str(sum(a for _,_,a in allocrows)),fifo=str(fifo),
  unpaid_invoices=sum(1 for v in rem.values() if v>0),unpaid_total=str(sum(v for v in rem.values() if v>0)),
  on_account=str(sum(left.values())))
print(stats); print('matched',matched)
# ---- banks
banks={}
for r in pays:
    if r['chq'].strip():
        b=clean(r['bank'])
        if 'الاهلي الاردني' in key(b) or 'الأهلي' in b: banks[r['bank']]=('البنك الأهلي الأردني','البنك الاهلي الاردني')
        else: banks[r['bank']]=(b,key(b)[:100])
print(banks.values().__class__, set(banks.values()))
# ---- SQL
mig=open(os.path.join(ROOT,'src/XtraPOS.Api/Data/Central/Migrations/070_CentralLegacySupplierImport.sql'),encoding='utf-8').read()
out=[]; W=out.append
W('-- Import of legacy swstore supplier history into central purchase tables. Generated by database/central/supplier-import/make-import.py.')
W('-- Idempotent: every row has a fixed id from its legacy serial; a second run adds only rows that are new in swstore.')
W('SET XACT_ABORT ON;'); W(mig); W('GO')
W('SET NOCOUNT ON;')
W("IF NOT EXISTS (SELECT 1 FROM dbo.Branches WHERE BranchID = '%s') THROW 50001, N'Store branch 04 not found', 1;"%BR)
W('CREATE TABLE #map (Raw nvarchar(400) COLLATE Arabic_CI_AS NOT NULL, Name nvarchar(200) NOT NULL, K nvarchar(200) NOT NULL);')
seen={}
for rn,v in sorted(mapping.items()):
    seen.setdefault(rn.rstrip().lower(),(rn,v))
items=list(seen.values())
assert len({(rn.rstrip().lower()) for rn,_ in items})==len(items)
print('map rows',len(items),'of',len(mapping))
for i in range(0,len(items),200):
    W('INSERT INTO #map VALUES '+',\n'.join(f'({q(rn)},{q(nm)},{q(k)})' for rn,(nm,k) in items[i:i+200])+';')
W('CREATE TABLE #bank (Raw nvarchar(400) COLLATE Arabic_CI_AS NOT NULL, Name nvarchar(100) NOT NULL, K nvarchar(100) NOT NULL);')
bseen={}
for rn,v in banks.items(): bseen.setdefault(rn.rstrip().lower(),(rn,v))
W('INSERT INTO #bank VALUES '+',\n'.join(f'({q(rn)},{q(nm)},{q(k)})' for rn,(nm,k) in bseen.values())+';')
W('CREATE TABLE #skip (InvoiceNumber int NOT NULL PRIMARY KEY);')
W('INSERT INTO #skip VALUES '+','.join(f'({n})' for n in sorted(SKIP_INVOICES))+';')
W(open(os.path.join(HERE,'import-body.sql'),encoding='utf-8').read())
W('CREATE TABLE #alloc (PaySerial int NOT NULL, InvoiceNumber int NOT NULL, Amount decimal(19,4) NOT NULL, Idx int NOT NULL);')
idx=collections.Counter(); rows=[]
for ser,num,amt in allocrows:
    idx[ser]+=1; rows.append(f'({ser},{num},{amt},{idx[ser]})')
for i in range(0,len(rows),900): W('INSERT INTO #alloc VALUES '+','.join(rows[i:i+900])+';')
W(open(os.path.join(HERE,'import-tail.sql'),encoding='utf-8').read())
open(OUT,'w',encoding='utf-8').write('\n'.join(out))
print('bytes',sum(len(x.encode()) for x in out))

# ids in the template
t=open(OUT,encoding='utf-8').read().replace("'BUSINESS'","'422CDA3A-498B-4EAE-9EDA-1DB23E399AE1'").replace("'BRANCH'","'78E49B74-00F6-F111-B965-8851FB5E3DDC'")
open(OUT,'w',encoding='utf-8').write(t)
