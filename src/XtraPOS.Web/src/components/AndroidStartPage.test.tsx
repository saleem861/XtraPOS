import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { AndroidStartPage } from "./AndroidStartPage";

let onScan: (text: string) => void = () => undefined;
vi.mock("./ScanButton", () => ({ CodeScannerOverlay: (props: { onScan: (text: string) => void }) => { onScan = props.onScan; return <div>scanner</div>; } }));
vi.mock("../scan/codeScanner", () => ({ cameraAvailable: () => true }));

afterEach(cleanup);

async function scan(text: string) {
  fireEvent.click(screen.getByRole("button", { name: "مسح الرمز" }));
  onScan(text);
}

const link = "https://app.vellpos.com/?link=XQ-abcdefghijklmnop";
const card = "https://app.vellpos.com/membership/card/abcdefgh12?s=0a1b";

describe("AndroidStartPage", () => {
  it("accepts only the add-phone code", async () => {
    const navigate = vi.fn();
    render(<AndroidStartPage navigate={navigate} />);
    expect(screen.queryByText("عندي بطاقة من قبل")).toBeNull();
    await scan(card);
    expect(navigate).not.toHaveBeenCalled();
    expect((await screen.findByRole("alert")).textContent).toContain("إضافة موبايل جديد");
    await scan(link);
    expect(navigate).toHaveBeenCalledWith("/?link=XQ-abcdefghijklmnop");
  });

  it("offers the sign-in by mobile number under the scan", () => {
    const navigate = vi.fn();
    render(<AndroidStartPage navigate={navigate} />);
    fireEvent.click(screen.getByRole("button", { name: "الدخول برقم الموبايل" }));
    expect(navigate).toHaveBeenCalledWith("/?staff=1");
  });
});
