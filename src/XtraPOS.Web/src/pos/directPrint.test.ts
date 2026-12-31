import { expect, it } from "vitest";
import { directPrintFile } from "./directPrint";

it("makes a file for the browser and site in use, with Windows line ends", () => {
  const chrome = directPrintFile("AB12", "https://app.vellpos.com/pos?x=1", "Windows NT 10.0 Chrome/145 Safari/537");
  expect(chrome).toContain("$site = 'https://app.vellpos.com'\r\n");
  expect(chrome).toContain("$name = 'chrome'");
  expect(chrome).toContain("'vellpos-labels:AB12'");
  expect(chrome).toContain("'https://app.vellpos.com/api/labels/tickets/'");
  expect(chrome.match(/\n'@/g)).toHaveLength(1);
  expect(/__[A-Z]+__/.test(chrome)).toBe(false);
  expect(chrome.split("#VELLPOS#")).toHaveLength(2);
  expect(/[^\r]\n/.test(chrome)).toBe(false);
  expect(directPrintFile("AB12", "https://app.vellpos.com", "Windows NT 10.0 Chrome/145 Edg/145")).toContain("$name = 'msedge'");
});
