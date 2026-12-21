import { readdirSync } from "node:fs";
import { describe, expect, it } from "vitest";

// مجلد في public باسم صفحة (مثل /vendor) يجعل nginx يفتح المجلد بدل الصفحة ويرد 403 Forbidden.
const pages = ["vendor", "myLog", "membership", "passkey", "setup-preview", "customer-display"];

describe("public folders", () => {
  it("never share a name with a page of the site", () => {
    const folders = readdirSync("public", { withFileTypes: true }).filter((entry) => entry.isDirectory()).map((entry) => entry.name);
    expect(folders.filter((name) => pages.includes(name))).toEqual([]);
  });
});
