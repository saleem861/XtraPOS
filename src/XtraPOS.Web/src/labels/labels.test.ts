import { afterEach, describe, expect, it } from "vitest";
import { code128, codeProblem, moduleCount } from "./code128";
import { agentRequest, labelBoxes, labelProblem, labelsHtml, moduleWidth, pagesFor, paperCells, paperProblem, priceText, PRESETS, type LabelPaper } from "./layout";
import { addItem } from "./rows";
import { defaultSettings, readLabelSettings, saveLabelSettings } from "./settings";

const [roll, round, a4] = PRESETS;
const all = { company: true, name: true, details: true, price: true };
const shirt = { name: "بلوزة N&C Kids عمر 6-12", details: "", number: "010225003", price: 30 };

describe("باركود Code 128", () => {
  it("encodes digit pairs, single characters, and mixed text with the right checksum", () => {
    // «12»: البداية C (105) ثم 12 ثم المجموع (105+12)%103=14 ثم النهاية.
    expect(code128("12")).toBe("211232" + "112232" + "122231" + "2331112");
    // «A1»: البداية B (104) ثم 33 و17، والمجموع (104+33+34)%103=68.
    expect(code128("A1")).toBe("211214" + "111323" + "123221" + "141221" + "2331112");
    expect(moduleCount(code128("01231932"))).toBe(79);
    // الأصفار في أول الرقم جزء منه.
    expect(code128("0012")).not.toBe(code128("12"));
  });

  it("refuses Arabic and empty numbers with a clear reason", () => {
    expect(codeProblem("١٢٣")).toMatch(/عربية/);
    expect(codeProblem("")).toMatch(/بلا رقم/);
    expect(codeProblem("AB-12")).toBeNull();
  });
});

describe("ورق الملصقات", () => {
  it("fits every ready paper, and the round sheet fills A4 exactly", () => {
    for (const paper of PRESETS) expect(paperProblem(paper)).toBeNull();
    const last = paperCells(round).at(-3)!;
    expect([last.x + 55 + 15, last.y + 55 + 5]).toEqual([210, 297]);
    expect(paperCells(roll)).toEqual([{ x: 54, y: 0 }, { x: 1, y: 0 }]);
  });

  it("explains a paper that does not fit", () => {
    expect(paperProblem({ ...a4, width: 71 })).toMatch(/أعرض من الورق/);
    expect(paperProblem({ ...a4, height: 40 })).toMatch(/أطول من الورق/);
    expect(paperProblem({ ...a4, width: Number.NaN })).toMatch(/أكمل/);
  });

  it("mixes items in a row, leaves the odd cell blank, and starts at the first empty label", () => {
    expect(pagesFor([3, 4], roll)).toEqual([[0, 0], [0, 1], [1, 1], [1, -1]]);
    const pages = pagesFor([7], round, 13);
    expect(pages).toHaveLength(2);
    expect(pages[0].slice(12)).toEqual([-1, 0, 0]);
    expect(pages[1].filter((cell) => cell === 0)).toHaveLength(5);
    expect(pagesFor([], round, 4)).toEqual([]);
  });

  it("keeps every part inside the label, and inside the circle", () => {
    for (const paper of PRESETS) {
      for (const show of [all, { company: false, name: false, details: false, price: false }, { company: true, name: true, details: false, price: true }]) {
        const boxes = labelBoxes(paper, show, [{ ...shirt, details: "أحمر" }], "أزياء شاربل");
        for (const box of boxes) {
          for (const [x, y] of [[box.x, box.y], [box.x + box.w, box.y], [box.x, box.y + box.h], [box.x + box.w, box.y + box.h]]) {
            if (paper.round) expect(Math.hypot(x - 27.5, y - 27.5)).toBeLessThanOrEqual(27.5);
            else { expect(x).toBeGreaterThanOrEqual(0); expect(x).toBeLessThanOrEqual(paper.width); expect(y).toBeGreaterThanOrEqual(0); expect(y).toBeLessThanOrEqual(paper.height); }
          }
        }
        expect(boxes.some((box) => box.kind === "price")).toBe(show.price);
      }
    }
  });

  it("never squeezes a long number into unreadable bars", () => {
    expect(labelProblem("01231932", labelBoxes(roll, all, [shirt]))).toBeNull();
    expect(labelProblem("ABCDEFGHIJKLMNOP", labelBoxes(roll, all, [shirt]))).toMatch(/طويل/);
    expect(moduleWidth(code128("01231932"), 47)).toBeCloseTo(3 * 25.4 / 203, 5);
  });

  it("prints the exact price", () => {
    expect([priceText(12), priceText(12.5), priceText(12.255), priceText(1234), priceText(null)]).toEqual(["₪12", "₪12.50", "₪12.255", "₪1234", ""]);
  });

  it("writes the page size in millimetres and escapes names", () => {
    const html = labelsHtml({ paper: { ...roll, dx: 0.5, dy: -0.5 }, show: all, labels: [{ name: "<b>صنف</b>", details: "", number: "01231932", price: 5 }], pages: [[0, -1]] });
    // على الكمبيوتر بلا مقاس صفحة: كروم يرسل 105×25 «بالعرض» فتلفّه الطابعة وتطلع الملصقات بالطول.
    expect(html).toContain("@page{margin:0}");
    expect(html).toContain("left:54.5mm;top:-0.5mm");
    expect(html).toContain("&lt;b&gt;صنف");
    expect(html.match(/class="l"/g)).toHaveLength(1);
  });

  it("sends the branch app the same places the browser prints", () => {
    const request = agentRequest("job", "", { paper: roll, show: all, labels: [{ name: "صنف", details: "", number: "01231932", price: 5 }], pages: [[0, 0]] });
    expect(request).toMatchObject({ printerName: null, pageWidth: 105, pageHeight: 25, cells: [{ x: 54, y: 0 }, { x: 1, y: 0 }], pages: [[0, 0]] });
    expect(request.labels[0].bars).toBe(code128("01231932"));
    expect(request.boxes).toEqual(labelBoxes(roll, all, request.labels.map((label) => ({ ...label, price: 5 }))));
  });

  it("puts the company on top and the item name right above the bars", () => {
    const boxes = labelBoxes(roll, all, [shirt], "أزياء شاربل");
    expect(boxes.map((box) => box.kind)).toEqual(["company", "name", "bars", "number", "price"]);
    expect(boxes[1].y + boxes[1].h).toBeCloseTo(boxes[2].y, 1);
    expect(boxes[1]).toMatchObject({ lines: 1 });
    expect(boxes[1].h).toBeLessThan(5);
    expect(labelBoxes(roll, all, [{ ...shirt, name: "اسم صنف طويل جداً ".repeat(4) }])[0]).toMatchObject({ kind: "name", lines: 2 });
    expect(labelsHtml({ paper: roll, show: all, company: "أزياء شاربل", labels: [shirt], pages: [[0, 0]] })).toContain("أزياء شاربل");
  });

  it("sends the company to installed tools in a place they already draw", () => {
    const job = { paper: roll, show: all, company: "أزياء شاربل", labels: [shirt, { ...shirt, details: "أحمر" }], pages: [[0, 1]] };
    const request = agentRequest("job", "TSC", job);
    expect(request.boxes.map((box) => box.kind)).toEqual(["details", "name", "bars", "number", "price"]);
    expect(request.boxes[1]).toMatchObject({ lines: 2 });
    // الصنف بلا «حجم ولون» ينزل سطراً ليبقى ملاصقاً للباركود.
    expect(request.boxes[1].y + request.boxes[1].h).toBeCloseTo(request.boxes[2].y, 1);
    expect(request.labels.map(({ name, details }) => [name, details])).toEqual([[`\u00a0\n${shirt.name}`, "أزياء شاربل"], [`${shirt.name}\nأحمر`, "أزياء شاربل"]]);
  });
});

describe("قائمة الملصقات وإعداد الجهاز", () => {
  afterEach(() => localStorage.clear());
  const item = { itemId: "a", itemNumber: "01", itemName: "صنف", details: "", price: 5, supplyCount: 24, supplyAt: null };

  it("starts from the last supply, then adds one instead of repeating the item", () => {
    const first = addItem([], item);
    expect(first).toMatchObject([{ count: 24, source: "الكمية من آخر توريد" }]);
    expect(addItem(first, item)).toMatchObject([{ count: 25, source: "كمية يدوية" }]);
    expect(addItem([], { ...item, supplyCount: null })).toMatchObject([{ count: 1 }]);
  });

  it("saves papers on this device and ignores broken ones", () => {
    const custom: LabelPaper = { ...roll, id: "x", name: "رول صغير", width: 38, dx: 0.5 };
    saveLabelSettings({ ...defaultSettings(), papers: [...PRESETS, custom, { ...a4, id: "bad", width: 200 }], paperId: "x", printers: { x: "TSC" } });
    const read = readLabelSettings();
    expect(read.papers.map((paper) => paper.id)).toEqual(["roll", "round", "a4", "x"]);
    expect([read.paperId, read.printers.x, read.papers[3].dx]).toEqual(["x", "TSC", 0.5]);
    localStorage.setItem("vellpos.labels.v1", "{broken");
    expect(readLabelSettings()).toEqual(defaultSettings());
  });

  it("states the page size for phones, A4 and a turned roll", () => {
    const job = (paper: LabelPaper) => ({ paper, show: all, labels: [{ name: "صنف", details: "", number: "01231932", price: 5 }], pages: [[0, -1]] });
    expect(labelsHtml(job(PRESETS[0]), true)).toContain("@page{size:105mm 25mm;margin:0}");
    expect(labelsHtml(job({ ...PRESETS[0], turn: true }), false)).toContain("@page{size:105mm 25mm;margin:0}");
    expect(labelsHtml(job(PRESETS[2]), false)).toContain("@page{size:210mm 297mm;margin:0}");
    expect(agentRequest("j", "TSC", job({ ...PRESETS[0], turn: true })).turn).toBe(true);
    expect(agentRequest("j", "TSC", job(PRESETS[0])).turn).toBe(false);
  });
});
