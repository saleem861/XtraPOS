import { describe, expect, it } from "vitest";
import { asLoginEmployees, exactEmployee, suggestEmployees } from "./employeeSuggestions";

const employees = [
  { number: "3", name: "عبدالله ريان" },
  { number: "12", name: "طارق دعاس" },
  { number: "120", name: "أحمد" },
  { number: "905017083", name: "سليم جيوسي" },
];

describe("login employee suggestions", () => {
  it("lists numbers that start with the typed digits before names", () => {
    expect(suggestEmployees(employees, "12").map((item) => item.number)).toEqual(["12", "120"]);
  });

  it("finds an employee by part of the name, ignoring alef forms", () => {
    expect(suggestEmployees(employees, "احمد").map((item) => item.number)).toEqual(["120"]);
    expect(suggestEmployees(employees, "سليم").map((item) => item.number)).toEqual(["905017083"]);
  });

  it("shows the whole list for an empty field, up to the limit", () => {
    expect(suggestEmployees(employees, "", 2)).toHaveLength(2);
  });

  it("names the employee only for an exact number", () => {
    expect(exactEmployee(employees, " 12 ")?.name).toBe("طارق دعاس");
    expect(exactEmployee(employees, "1")).toBeUndefined();
  });

  it("ignores a response that is not a list", () => {
    expect(asLoginEmployees({ status: null })).toEqual([]);
    expect(asLoginEmployees([{ number: " 7 ", name: "x" }, { number: "" }, null])).toEqual([{ number: "7", name: "x" }]);
  });
});
