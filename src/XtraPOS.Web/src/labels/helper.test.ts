import { expect, it } from "vitest";
import { helperFile } from "./helper";

it("makes one self-contained file for this site, with Windows line ends", () => {
  const file = helperFile("AB12", "https://app.vellpos.com/labels");
  expect(file).toContain("'https://app.vellpos.com/api/labels/tickets/'");
  expect(file).toContain("'vellpos-labels:AB12'");
  expect(/__[A-Z]+__/.test(file)).toBe(false);
  expect(file.split("#VELLPOS#")).toHaveLength(2);
  expect(file.match(/\n'@/g)).toHaveLength(1);
  expect(/[^\r]\n/.test(file)).toBe(false);
});
