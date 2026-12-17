import { cleanup, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it } from "vitest";
import { ItemImageField } from "./ItemImageField";

afterEach(() => cleanup());

describe("ItemImageField", () => {
  it("offers capture and file selection", () => {
    render(<ItemImageField onChange={() => undefined} />);
    const capture = document.getElementById(screen.getByText("التقاط").getAttribute("for") ?? "") as HTMLInputElement;
    const file = document.getElementById(screen.getByText("اختيار ملف").getAttribute("for") ?? "") as HTMLInputElement;
    expect(capture.getAttribute("accept")).toBe("image/*");
    expect(capture.getAttribute("capture")).toBe("environment");
    expect(file.getAttribute("accept")).toBe("image/*");
    expect(file.hasAttribute("capture")).toBe(false);
  });
});
describe("ItemPhoto", () => {
  it("shows a remove button on an existing photo only when removal is allowed", async () => {
    const { ItemPhoto } = await import("./ItemImageField");
    const { fireEvent } = await import("@testing-library/react");
    const created: string[] = [];
    const original = URL.createObjectURL;
    URL.createObjectURL = () => { created.push("blob:x"); return "blob:x"; };
    URL.revokeObjectURL = () => undefined;
    let removed = 0;
    const load = () => Promise.resolve(new Blob(["x"], { type: "image/jpeg" }));
    render(<ItemPhoto load={load} itemId="a" size="full" alt="صورة الصنف" className="p" onRemove={() => { removed += 1; }} />);
    fireEvent.click(await screen.findByRole("button", { name: "حذف صورة الصنف" }));
    expect(removed).toBe(1);
    cleanup();
    render(<ItemPhoto load={load} itemId="a" size="full" alt="صورة الصنف" className="p" />);
    await screen.findByAltText("صورة الصنف");
    expect(screen.queryByRole("button", { name: "حذف صورة الصنف" })).toBeNull();
    URL.createObjectURL = original;
  });
});
