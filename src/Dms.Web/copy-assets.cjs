// Kopiert die benötigten Laufzeitdateien aus node_modules nach wwwroot/lib (keine CDNs, vollständig offline nutzbar).
const fs = require("node:fs");
const path = require("node:path");

const root = __dirname;
const lib = path.join(root, "wwwroot", "lib");

function copy(from, to) {
  fs.mkdirSync(path.dirname(to), { recursive: true });
  fs.cpSync(from, to, { recursive: true });
}

const fa = path.join(root, "node_modules", "@fortawesome", "fontawesome-free");
fs.rmSync(path.join(lib, "fontawesome"), { recursive: true, force: true });
for (const name of ["css/fontawesome.min.css", "css/solid.min.css", "css/regular.min.css", "webfonts", "LICENSE.txt"]) {
  copy(path.join(fa, name), path.join(lib, "fontawesome", name));
}

const pdf = path.join(root, "node_modules", "pdfjs-dist");
fs.rmSync(path.join(lib, "pdfjs"), { recursive: true, force: true });
for (const name of [
  "build/pdf.min.mjs",
  "build/pdf.worker.min.mjs",
  "web/pdf_viewer.mjs",
  "web/pdf_viewer.css",
  "web/images",
  "cmaps",
  "standard_fonts",
  "wasm",
  "iccs",
  "LICENSE",
]) {
  const source = path.join(pdf, name);
  if (fs.existsSync(source)) copy(source, path.join(lib, "pdfjs", name));
}

console.log("Assets nach wwwroot/lib kopiert.");
