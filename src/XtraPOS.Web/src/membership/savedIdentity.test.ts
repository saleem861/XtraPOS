import { describe, expect, it } from "vitest";
import { membershipFieldText, savedMembershipIdentity } from "./savedIdentity";

describe("membershipFieldText", () => {
  it("shows every linked account separated by a comma", () => {
    expect(membershipFieldText(["a@gmail.com", "b@icloud.com"])).toBe("a@gmail.com, b@icloud.com");
  });

  it("adds the freshly registered account that waits for save", () => {
    expect(membershipFieldText(["a@gmail.com"], "new@gmail.com")).toBe("a@gmail.com, new@gmail.com");
  });

  it("does not repeat an account that is already linked", () => {
    expect(membershipFieldText(["a@gmail.com"], "A@gmail.com")).toBe("a@gmail.com");
  });

  it("hides raw ids and falls back to the summary display", () => {
    expect(membershipFieldText(["0b5f3c2e-1111-2222-3333-444455556666"], "", "x@gmail.com")).toBe("x@gmail.com");
    expect(membershipFieldText([], "scan@gmail.com")).toBe("scan@gmail.com");
    expect(savedMembershipIdentity("0b5f3c2e-1111-2222-3333-444455556666")).toBe("");
  });
});
