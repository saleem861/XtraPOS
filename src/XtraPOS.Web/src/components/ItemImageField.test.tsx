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