// خدمتا Twilio Verify وLahza محلياً لتجربة البوابة في المتصفح بلا حسابات حقيقية ولا خصم.
// التشغيل: node tests/sandbox/fake-providers.mjs [portalOrigin]  — يستمع على 127.0.0.1:5790 فقط. رمز الدخول 246810.
// الموقع الحقيقي يتجاهل عناوين BaseUrl هذه، فلا يمكن محاكاة دفع عليه.
import { createHmac } from "node:crypto";
import { createServer } from "node:http";

const port = 5790;
const portal = process.argv[2] ?? "http://localhost:5780";
const key = process.env.LAHZA_KEY ?? "sk_test_local_only";
const checkouts = new Map();
const transactions = new Map();
const refunds = new Map();
const phones = new Set();
let nextId = 9000;

const json = (response, status, value) => {
  response.writeHead(status, { "Content-Type": "application/json" });
  response.end(JSON.stringify(value));
};

async function webhook(event, data) {
  const body = JSON.stringify({ event, data });
  const signature = createHmac("sha256", key).update(body).digest("hex");
  await fetch(`${portal}/api/payments/lahza/webhook`, { method: "POST", headers: { "Content-Type": "application/json", "x-lahza-signature": signature }, body }).catch(() => undefined);
}

createServer(async (request, response) => {
  const url = new URL(request.url, `http://127.0.0.1:${port}`);
  let body = "";
  for await (const chunk of request) body += chunk;
  const path = url.pathname;

  if (path.endsWith("/Verifications")) {
    phones.add(new URLSearchParams(body).get("To"));
    return json(response, 201, { status: "pending" });
  }
  if (path.endsWith("/VerificationCheck")) {
    const form = new URLSearchParams(body);
    if (!phones.has(form.get("To"))) return json(response, 404, { code: 20404 });
    if (form.get("Code") !== "246810") return json(response, 200, { status: "pending" });
    phones.delete(form.get("To"));
    return json(response, 200, { status: "approved" });
  }

  if (path.startsWith("/pay/")) {
    const reference = path.slice(5);
    const checkout = checkouts.get(reference);
    if (!checkout) return json(response, 404, {});
    const result = url.searchParams.get("result");
    if (!result) {
      response.writeHead(200, { "Content-Type": "text/html; charset=utf-8" });
      return response.end(`<h1>صفحة دفع وهمية</h1><p>${Number(checkout.amount) / 100} ${checkout.currency}</p><a id="ok" href="?result=success">نجاح</a> <a id="bad" href="?result=failed">فشل</a> <a id="wait" href="?result=pending">معلّق</a>`);
    }
    const data = { id: ++nextId, reference, status: result, domain: "test", amount: Number(checkout.amount), currency: checkout.currency, metadata: checkout.metadata };
    if (result !== "pending") {
      transactions.set(reference, data);
      if (result === "success") void webhook("charge.success", data);
    }
    response.writeHead(302, { Location: checkout.callback_url });
    return response.end();
  }

  if (request.headers.authorization !== `Bearer ${key}`) return json(response, 401, { status: false });
  if (path === "/transaction/initialize") {
    const data = JSON.parse(body);
    checkouts.set(data.reference, data);
    return json(response, 200, { status: true, data: { authorization_url: `http://127.0.0.1:${port}/pay/${data.reference}`, access_code: "x", reference: data.reference } });
  }
  if (path.startsWith("/transaction/verify/")) {
    const found = transactions.get(path.slice("/transaction/verify/".length));
    return found ? json(response, 200, { status: true, data: found }) : json(response, 404, { status: false });
  }
  if (path === "/transaction") return json(response, 200, { status: true, data: [...transactions.values()].filter((item) => item.status === "success") });
  if (path === "/refund" && request.method === "POST") {
    const wanted = JSON.parse(body);
    const paid = [...transactions.values()].find((item) => String(item.id) === String(wanted.transaction));
    if (!paid) return json(response, 404, { status: false });
    refunds.set(paid.reference, "processed");
    return json(response, 200, { status: true, data: { status: "pending" } });
  }
  if (path === "/refund") {
    const status = refunds.get(url.searchParams.get("reference"));
    return json(response, 200, { status: true, data: status ? [{ status }] : [] });
  }
  return json(response, 404, { status: false });
}).listen(port, "127.0.0.1", () => console.log(`fake providers on http://127.0.0.1:${port}`));
