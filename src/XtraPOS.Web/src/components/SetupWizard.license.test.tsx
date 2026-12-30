import { useState } from "react";
import { cleanup, render, screen } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { emptyBranchSetup, type BranchSetupInput } from "../types/setup";
import { canAdvance, isCentralLinkedNewBranch, visibleSteps } from "../setup/wizardFlow";
import { newCompanyLicenseProblem, type LicensePreview } from "../api/license";
import { rememberActivationCode, takeActivationCode } from "../setup/activation";
import { SetupWizard } from "./SetupWizard";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const licensed: BranchSetupInput = { ...emptyBranchSetup, deviceRole: "MainBranch", roleLocked: true, licenseRequired: true };

const preview: LicensePreview = {
  companyName: "شركة النور",
  kind: "Central",
  status: "Unused",
  maxBranches: 3,
  maxDevices: 10,
  expiresAt: null,
  centralDatabase: "Noor_Central",
  activated: false,
};

describe("new company with a license", () => {
  it("a code brought from the subscription account is checked without pressing anything", async () => {
    const fetchMock = vi.fn((_input: RequestInfo | URL, _init?: RequestInit) => Promise.resolve(new Response(JSON.stringify(preview), { status: 200, headers: { "Content-Type": "application/json" } })));
    vi.stubGlobal("fetch", fetchMock);
    function Host() {
      const [value, setValue] = useState<BranchSetupInput>({ ...licensed, licenseCode: "XL-ABCD-EFGH-JK" });
      return <SetupWizard value={value} onChange={setValue} onCancel={() => undefined} onSubmit={() => undefined} />;
    }
    render(<Host />);
    expect(await screen.findByText("شركة النور")).toBeTruthy();
    expect(fetchMock.mock.calls.filter(([url]) => String(url).includes("/api/license/check"))).toHaveLength(1);
  });

  it("the activation code is read once and never stays in the browser", () => {
    rememberActivationCode("XL-ABCD-EFGH-JK");
    expect(takeActivationCode()).toBe("XL-ABCD-EFGH-JK");
    expect(takeActivationCode()).toBeNull();
  });

  it("asks for the license code first and stops there until it is checked", () => {
    expect(visibleSteps(licensed)).toEqual(["license"]);
    expect(canAdvance(licensed, "license")).toBe(false);
  });

  it("skips central and company-name steps for a central license, and creates the first admin here", () => {
    const draft: BranchSetupInput = {
      ...licensed,
      licenseCode: "XL-ABCD-EFGH-JK",
      licenseKind: "Central",
      licenseCompany: "شركة النور",
      businessName: "شركة النور",
      operatingMode: "CentralManagement",
      linkToCentral: "yes",
      branchIntent: "new",
      branchLocation: "Local",
      eulaAccepted: true,
    };
    const steps = visibleSteps(draft);
    expect(steps[0]).toBe("license");
    expect(steps).not.toContain("branchMode");
    expect(steps).not.toContain("centralIntent");
    expect(steps).not.toContain("centralConnection");
    expect(steps).not.toContain("businessIdentity");
    expect(steps).toContain("admin");
    expect(canAdvance(draft, "license")).toBe(true);
    expect(canAdvance({ ...draft, eulaAccepted: false }, "license")).toBe(false);
    expect(isCentralLinkedNewBranch(draft)).toBe(false);
  });

  it("keeps the old flow when the license step is not required", () => {
    const steps = visibleSteps({ ...emptyBranchSetup, deviceRole: "MainBranch", roleLocked: true });
    expect(steps).not.toContain("license");
    expect(steps).toContain("branchMode");
  });

  it("refuses a used, suspended or expired code", () => {
    expect(newCompanyLicenseProblem(preview)).toBeNull();
    expect(newCompanyLicenseProblem({ ...preview, activated: true })).toMatch("مستعمل");
    expect(newCompanyLicenseProblem({ ...preview, status: "Suspended" })).toMatch("موقوف");
    expect(newCompanyLicenseProblem({ ...preview, status: "Expired" })).toMatch("انتهت");
  });

  it("checks the code on the site and fills the company from the license", async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify(preview), { status: 200, headers: { "Content-Type": "application/json" } }));
    vi.stubGlobal("fetch", fetchMock);
    function Host() {
      const [value, setValue] = useState<BranchSetupInput>(licensed);
      return (
        <>
          <SetupWizard value={value} onChange={setValue} onCancel={() => undefined} onSubmit={() => undefined} />
          <output data-testid="mode">{value.operatingMode}|{value.businessName}|{value.licenseCode}</output>
          <output data-testid="eula">{String(Boolean(value.eulaAccepted))}</output>
        </>
      );
    }
    render(<Host />);
    const user = userEvent.setup();

    expect(screen.getByRole("heading", { name: "رمز الترخيص" })).toBeTruthy();
    await user.type(screen.getByLabelText("رمز الترخيص"), "xlabcdefghjk");
    await user.click(screen.getByRole("button", { name: "تحقق من الرمز" }));

    expect(await screen.findByText("إدارة مركزية")).toBeTruthy();
    expect(screen.getByTestId("mode").textContent).toBe("CentralManagement|شركة النور|XL-ABCD-EFGH-JK");
    expect(fetchMock).toHaveBeenCalledWith("/api/license/check", expect.objectContaining({ method: "POST" }));

    const eula = screen.getByRole("link", { name: "اتفاقية ترخيص VellPOS" });
    expect(eula.getAttribute("href")).toBe("/eula.html");
    expect(screen.getByTestId("eula").textContent).toBe("false");
    await user.click(screen.getByRole("checkbox"));
    expect(screen.getByTestId("eula").textContent).toBe("true");
  });

  it("lets a company that is already activated only join its central without a code", async () => {
    function Host() {
      const [value, setValue] = useState<BranchSetupInput>(licensed);
      return (
        <>
          <SetupWizard value={value} onChange={setValue} onCancel={() => undefined} onSubmit={() => undefined} />
          <output data-testid="required">{String(value.licenseRequired)}</output>
          <output data-testid="mode">{`${value.operatingMode}/${value.centralIntent}/${value.centralAction}/${String(value.existingCompany)}`}</output>
        </>
      );
    }
    render(<Host />);
    await userEvent.setup().click(screen.getByRole("button", { name: "شركتي مفعّلة من قبل — أضف فرعاً لمركزها" }));
    expect(screen.getByTestId("required").textContent).toBe("false");
    expect(screen.getByTestId("mode").textContent).toBe("CentralManagement/existing/existing/true");
    // لا خطوة «يتبع إدارة مركزية؟» (فلا «فرع مستقل» بلا ترخيص)، ولا «مركز جديد».
    expect(screen.queryByRole("radio", { name: /^لا/ })).toBeNull();
  });
});
