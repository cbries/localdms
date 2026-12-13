import assert from "node:assert/strict";
import { test } from "node:test";

globalThis.document = { querySelector: () => null };
const { hasFragmentedOcrLines } = await import("../../src/Dms.Web/wwwroot/js/details.js");

test("erkennt viele kurze OCR-Zeilen auch mit Leerzeilen", () => {
  const text = ["A", "B", "C", "DE", "EF", "Text", "Wort", "Zeile"].join("\n\n");
  assert.equal(hasFragmentedOcrLines({ source: "Ocr", text }), true);
});

test("belässt normale OCR- und andere Texte in ihrer ursprünglichen Darstellung", () => {
  const normal = Array(8).fill("Eine normale Textzeile").join("\n");
  const fragmented = Array(8).fill("A").join("\n");
  assert.equal(hasFragmentedOcrLines({ source: "Ocr", text: normal }), false);
  assert.equal(hasFragmentedOcrLines({ source: "Embedded", text: fragmented }), false);
  assert.equal(hasFragmentedOcrLines({ source: "Ocr", text: "A\nB" }), false);
  assert.equal(hasFragmentedOcrLines({ source: "Ocr", text: "" }), false);
});
