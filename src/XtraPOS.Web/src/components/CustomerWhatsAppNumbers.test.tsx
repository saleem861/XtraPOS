// @vitest-environment jsdom
import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { CustomerWhatsAppNumbers } from "./CustomerWhatsAppNumbers";

const session = { deviceId: "d1", deviceToken: "t", businessName: "محل", branchName: "فرع" } as unknown as DeviceSession;
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
const row = (numberId: number, local: string, source = "WhatsApp") => ({ numberId, phoneE164: `+970${local.slice(1)}`, local, source, addedAtUtc: "2026-12-25T20:00:00Z", addedBy: null });

describe("أرقام واتساب المربوطة بالزبون", () => {
  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  function server(initial: ReturnType<typeof row>[]) {
    let rows = initial;
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      const method = init?.method ?? "GET";
      calls.push(`${method} ${url} ${init?.body ? String(init.body) : ""}`.trim());
      if (method === "POST") {
        const phone = (JSON.parse(String(init?.body)) as { phone: string }).phone;
        if (phone === "0599999999") return json({ message: "الرقم مربوط بزبون آخر: سامر." }, 409);
        rows = [...rows, row(rows.length + 10, phone, "Manual")];
      }
      if (method === "DELETE") rows = rows.filter((item) => !String(url).endsWith(`/${item.numberId}`));
      return json(rows);
    }));
    return calls;
  }

  it("lists every number, adds one by hand without a limit, and deletes one", async () => {
    const calls = server([row(1, "0591111111"), row(2, "0592222222"), row(3, "0593333333")]);
    vi.stubGlobal("confirm", () => true);
    const manager = userEvent.setup();
    render(<CustomerWhatsAppNumbers session={session} customerId="c1" canEdit />);
    expect(await screen.findByText("0592222222")).toBeTruthy();
    expect(screen.getByText("3 أرقام")).toBeTruthy();

    await manager.type(screen.getByRole("textbox", { name: "رقم واتساب جديد" }), "0594444444");
    await manager.click(screen.getByRole("button", { name: "إضافة الرقم" }));
    expect(await screen.findByText("0594444444")).toBeTruthy();
    expect(screen.getByText("أضيف يدوياً")).toBeTruthy();
    expect(screen.getByText("4 أرقام")).toBeTruthy();
    expect((screen.getByRole("textbox", { name: "رقم واتساب جديد" }) as HTMLInputElement).value).toBe("");

    await manager.click(screen.getAllByRole("button", { name: "حذف" })[0]);
    await waitFor(() => expect(screen.queryByText("0591111111")).toBeNull());
    expect(calls).toContain('POST /api/customers/c1/whatsapp-numbers {"phone":"0594444444"}');
    expect(calls).toContain("DELETE /api/customers/c1/whatsapp-numbers/1");
  });

  it("shows the server's reason when the number belongs to another customer", async () => {
    server([]);
    const manager = userEvent.setup();
    render(<CustomerWhatsAppNumbers session={session} customerId="c1" canEdit />);
    expect(await screen.findByText("لا أرقام")).toBeTruthy();
    await manager.type(screen.getByRole("textbox", { name: "رقم واتساب جديد" }), "0599999999");
    await manager.click(screen.getByRole("button", { name: "إضافة الرقم" }));
    expect(await screen.findByText("الرقم مربوط بزبون آخر: سامر.")).toBeTruthy();
  });

  it("only shows the numbers to someone who cannot edit the customer", async () => {
    server([row(1, "0591111111")]);
    render(<CustomerWhatsAppNumbers session={session} customerId="c1" canEdit={false} />);
    expect(await screen.findByText("0591111111")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "حذف" })).toBeNull();
    expect(screen.queryByRole("textbox", { name: "رقم واتساب جديد" })).toBeNull();
  });
});
