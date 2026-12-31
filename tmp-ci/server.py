import json
from http.server import *
jobs=json.load(open('tmp-ci/jobs.json',encoding='utf-8'))
class H(BaseHTTPRequestHandler):
    def do_GET(s):
        j=jobs.pop(s.path.split('/')[-1],None)
        s.send_response(200 if j or s.path=='/' else 404); s.send_header('Content-Type','application/json; charset=utf-8'); s.end_headers()
        if j: s.wfile.write(json.dumps(j,ensure_ascii=False).encode())
    def do_POST(s):
        b=s.rfile.read(int(s.headers['Content-Length'])).decode()
        open('tmp-ci/results.txt','a',encoding='utf-8').write(s.path[-12:]+' '+b+'\n'); s.send_response(204); s.end_headers()
    def log_message(s,*a): pass
ThreadingHTTPServer(('127.0.0.1',8123),H).serve_forever()
