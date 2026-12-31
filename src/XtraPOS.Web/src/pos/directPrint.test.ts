import { expect, it } from "vitest";
import { directPrintFile } from "./directPrint";

it("makes a file for the browser and site in use, with Windows line ends", () => {
  const chrome = directPrintFile("receipts", "https://app.vellpos.com/pos?x=1", "Windows NT 10.0 Chrome/145 Safari/537");
  expect(chrome).toContain("$site = 'https://app.vellpos.com'\r\n");
  expect(chrome).toContain("$name = 'chrome'");
  expect(chrome.split("#VELLPOS#")).toHaveLength(2);
  expect(/[^\r]\n/.test(chrome)).toBe(false);
  expect(chrome).toContain("$flag = '--kiosk-printing'\r\n$other = '--disable-print-preview'");
  const labels = directPrintFile("labels", "https://app.vellpos.com", "Windows NT 10.0 Chrome/145 Edg/145");
  expect(labels).toContain("$name = 'msedge'");
  expect(labels).toContain("$flag = '--disable-print-preview'\r\n$other = '--kiosk-printing'");
  expect(/__[A-Z]+__/.test(chrome + labels)).toBe(false);
});
