import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { SupplierField } from "./SupplierField";

const suppliers = ["الغول للتجارة", "الغزال", "النور"];

function Harness({ onEnter }: { onEnter?: () => void }) {
  const [value, setValue] = useState("");
  return <SupplierField value={value} suppliers={suppliers} onChange={setValue} onEnter={onEnter} />;
}

describe("SupplierField", () => {
  afterEach(cleanup);

  it("shows suggestions without filling the typed text", async () => {
    render(<Harness />);
    const input = screen.getByRole("combobox");
    await userEvent.type(input, "الغ");
    expect(input).toHaveProperty("value", "الغ");
    expect(screen.getAllByRole("option").map((o) => o.textContent)).toEqual(expect.arrayContaining(["الغول للتجارة", "الغزال"]));
  });

  it("Enter without choosing keeps the typed text", async () => {
    const onEnter = vi.fn();
    render(<Harness onEnter={onEnter} />);
    const input = screen.getByRole("combobox");
    await userEvent.type(input, "الغ{Enter}");
    expect(input).toHaveProperty("value", "الغ");
    expect(onEnter).toHaveBeenCalled();
  });

  it("arrow down then Enter picks the first suggestion", async () => {
    render(<Harness />);
    const input = screen.getByRole("combobox");
    await userEvent.type(input, "الغ{ArrowDown}{Enter}");
    expect(suppliers).toContain((input as HTMLInputElement).value);
    expect((input as HTMLInputElement).value).not.toBe("الغ");
  });

  it("clicking a suggestion picks it", async () => {
    render(<Harness />);
    const input = screen.getByRole("combobox");
    await userEvent.type(input, "النو");
    await userEvent.click(screen.getByRole("option", { name: "النور" }));
    expect(input).toHaveProperty("value", "النور");
  });
});
