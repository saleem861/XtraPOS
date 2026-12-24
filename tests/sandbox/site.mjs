// بديل nginx للتجربة المحلية: يقدم الواجهة المبنية بترويسات الحماية نفسها (deploy/app-site/app-site.sh) ويمرر ‎/api إلى الخادم.
// التشغيل: node tests/sandbox/site.mjs [apiOrigin] ثم http://localhost:5780/account
import { readFile } from "node:fs/promises";
import { createServer, request as forward } from "node:http";
import { extname, join, normalize } from "node:path";
import { fileURLToPath } from "node:url";

const api = new URL(process.argv[2] ?? "http://127.0.0.1:5781");
const root = fileURLToPath(new URL("../../src/XtraPOS.Web/dist/", import.meta.url));
const types = { ".html": "text/html; charset=utf-8", ".js": "text/javascript", ".css": "text/css", ".svg": "image/svg+xml", ".json": "application/json", ".woff2": "font/woff2", ".png": "image/png", ".webmanifest": "application/manifest+json", ".wasm": "application/wasm" };
const guarded = {
  "Content-Security-Policy": "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self'; connect-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'",
  "X-Content-Type-Options": "nosniff",
  "X-Frame-Options": "DENY",
  "Referrer-Policy": "strict-origin-when-cross-origin",
};

createServer(async (request, response) => {
  const { pathname } = new URL(request.url, "http://localhost");
  if (pathname.startsWith("/api/")) {
    const upstream = forward({ host: api.hostname, port: api.port, method: request.method, path: request.url, headers: request.headers }, (answer) => {
      response.writeHead(answer.statusCode, answer.headers);
      answer.pipe(response);
    });
    upstream.on("error", () => { response.writeHead(502); response.end(); });
    request.pipe(upstream);
    return;
  }
  const headers = /^\/(account|vendor)\/?$/.test(pathname) ? guarded : {};
  const file = normalize(pathname).replace(/^(\.\.[/\\])+/, "");
  try {
    if (!extname(file)) throw new Error("route");
    const body = await readFile(join(root, file));
    response.writeHead(200, { "Content-Type": types[extname(file)] ?? "application/octet-stream", ...headers });
    response.end(body);
  } catch {
    if (extname(file)) { response.writeHead(404); response.end(); return; }
    response.writeHead(200, { "Content-Type": types[".html"], "Cache-Control": "no-cache", ...headers });
    response.end(await readFile(join(root, "index.html")));
  }
}).listen(5780, "127.0.0.1", () => console.log("site on http://localhost:5780"));
