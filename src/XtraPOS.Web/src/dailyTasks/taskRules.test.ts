import { describe, expect, it } from "vitest";
import type { DailyTask, TaskField } from "../api/dailyTasks";
import { answerText, blankTask, completion, copyDefinition, exampleDefinition, missingAnswer, moveTask, pasteTask, peopleOf, repeatText, sortTasks, withSection } from "./taskRules";

const task = (patch: Partial<DailyTask>): DailyTask => ({
  id: "t", title: "مهمة", details: null, section: null, priority: 2, weight: 1, status: "Pending", dueKind: "day", opensAt: null, dueAt: null, late: false, issue: false, locked: false, shared: false,
  employeeId: "e1", employeeName: "سامي", branchId: "b1", branchName: "الفرع الاول", templateId: "m1", finishedAt: null, doneBy: null, reason: null, canUndo: false, fields: [], values: {}, version: 1, ...patch,
});
const field = (patch: Partial<TaskField>): TaskField => ({ key: "f", kind: "text", label: "حقل", required: true, ...patch });

describe("daily task rules", () => {
  it("puts late work first and finished work last", () => {
    const sorted = sortTasks([task({ id: "done", status: "Done" }), task({ id: "later", dueAt: "2026-12-26T15:00:00Z" }), task({ id: "soon", dueAt: "2026-12-26T10:00:00Z" }), task({ id: "late", late: true }), task({ id: "unable", status: "Unable" })]);
    expect(sorted.map((entry) => entry.id)).toEqual(["late", "soon", "later", "unable", "done"]);
  });

  it("weighs completion and says nothing applies when there is no work", () => {
    expect(completion([task({ weight: 3, status: "Done" }), task({ weight: 1 })])).toBe(75);
    expect(completion([])).toBeNull();
  });

  it("does not count the tasks of someone who did not attend", () => {
    const rows = peopleOf({ absent: ["e1"] }, [task({}), task({ employeeId: "e2", employeeName: "ليلى", late: true })]);
    expect(rows.map((row) => [row.name, row.absent, row.rate])).toEqual([["ليلى", false, 0], ["سامي", true, null]]);
  });

  it("asks for a missing answer, then for the reason of a problem", () => {
    const inspect = field({ kind: "inspect", label: "المولد", options: ["الوقود", "الزيت"] });
    expect(missingAnswer([inspect], { f: { list: ["ok", ""] } })).toBe("أكمل «المولد».");
    expect(missingAnswer([inspect], { f: { list: ["ok", "bad"] } })).toBe("اكتب سبب «المولد».");
    expect(missingAnswer([inspect], { f: { list: ["ok", "bad"], reason: "ناقص" } })).toBe("");
    expect(answerText(inspect, { list: ["ok", "bad"], reason: "ناقص" })).toBe("خلل: الزيت (ناقص)");
    expect(missingAnswer([field({ kind: "number", min: 2, max: 8 })], { f: { text: "9" } })).toBe("اكتب سبب «حقل».");
    expect(missingAnswer([field({ kind: "match" })], { f: { text: "bad" } })).toBe("");
  });

  it("moves a task and keeps its own section, and names sections on the task", () => {
    const [a, b, c] = [{ ...blankTask("one"), key: "a" }, { ...blankTask("one"), key: "b" }, { ...blankTask("two"), key: "c" }];
    expect(moveTask([a, b, c], "a", "c").map((entry) => [entry.key, entry.section])).toEqual([["b", "one"], ["c", "two"], ["a", "one"]]);
    const definition = { ...exampleDefinition(), sections: [{ key: "one", name: "التنظيف" }, { key: "two", name: "الفحص" }], tasks: [a, b, c] };
    // اسم موجود: يُستعمل قسمه. والقسم الذي لم تبق فيه مهمة يُحذف.
    const moved = withSection(definition, definition.tasks, "c", " التنظيف ");
    expect([moved.tasks[2].section, moved.sections.map((section) => section.key)]).toEqual(["one", ["one"]]);
    const named = withSection(definition, definition.tasks, "a", "النواقص");
    expect(named.sections.map((section) => section.name)).toEqual(["التنظيف", "الفحص", "النواقص"]);
    expect(withSection(definition, definition.tasks, "c", null).tasks[2].section).toBeNull();
    // اللصق في نموذج آخر: يأخذ القسم بالاسم، بمفتاح جديد للمهمة.
    const pasted = pasteTask({ ...definition, sections: [], tasks: [{ ...a, section: null }] }, { task: c, section: "الفحص" }, "a");
    expect(pasted.tasks.map((entry) => entry.key === "c")).toEqual([false, false]);
    expect(pasted.sections.find((section) => section.key === pasted.tasks[1].section)?.name).toBe("الفحص");
  });

  it("copies a template with its own task keys", () => {
    const original = exampleDefinition();
    const copy = copyDefinition(original);
    expect(copy.tasks.map((entry) => entry.title)).toEqual(original.tasks.map((entry) => entry.title));
    expect(copy.tasks.some((entry) => original.tasks.some((source) => source.key === entry.key))).toBe(false);
  });

  it("says the repetition in words", () => {
    expect(repeatText({ kind: "week", days: [1, 6] })).toBe("كل السبت، الاثنين");
    expect(repeatText({ kind: "days", every: 2, from: "2026-12-26" })).toBe("كل يومين");
  });
});
