// Einstellungen (nur Administratoren): kleine Helfer für Allgemein, Quellen, KI-Modelle, Benutzer und System.
// Alle Seiten funktionieren auch ohne JavaScript – dieses Modul ergänzt Komfortfunktionen.
import {
  $,
  $$,
  api,
  ApiError,
  copyText,
  escapeHtml,
  flashAfterReload,
  formatBytes,
  formatNumber,
  poll,
  readJsonScript,
  setBusy,
  toast,
  toastError,
} from "./core.js";

const pageUrl = (query) => `${location.pathname}?${query}`;

// ---------------------------------------------------------------------------------------------
// Allgemein: Ollama-Verbindung testen
// ---------------------------------------------------------------------------------------------

const ollamaTest = $("[data-ollama-test]");
const ollamaUrl = $("[data-ollama-url]");
const ollamaResult = $("[data-ollama-result]");
if (ollamaTest && ollamaUrl && ollamaResult) {
  const show = (html = "", css = "") => {
    ollamaResult.className = `text-sm ${css}`;
    ollamaResult.innerHTML = html;
  };
  const fail = (message) => show(`<i class="fa-solid fa-plug-circle-xmark mr-1"></i>${escapeHtml(message)}`, "text-red-700 dark:text-red-300");

  ollamaTest.addEventListener("click", async () => {
    const url = ollamaUrl.value.trim();
    if (!url) {
      fail("Bitte zuerst eine Adresse eingeben.");
      ollamaUrl.focus();
      return;
    }
    const restore = setBusy(ollamaTest, "Teste …");
    show();
    try {
      const status = await api(pageUrl(`handler=TestOllama&url=${encodeURIComponent(url)}`));
      if (status?.available) {
        show(
          `<i class="fa-solid fa-circle-check mr-1"></i>Verbunden${status.version ? ` · Ollama ${escapeHtml(status.version)}` : ""}. Zum Übernehmen „Speichern“ wählen.`,
          "text-green-700 dark:text-green-300",
        );
      } else {
        fail(status?.error || "Der Server ist nicht erreichbar.");
      }
    } catch (error) {
      fail(error?.message || "Test fehlgeschlagen.");
    } finally {
      restore();
    }
  });
  ollamaUrl.addEventListener("input", () => show());
}

// ---------------------------------------------------------------------------------------------
// Allgemein: OCR-Sprachen per Klick zusammenstellen (Reihenfolge = Priorität)
// ---------------------------------------------------------------------------------------------

const languagesInput = $("[data-ocr-languages]");
const languageChips = $$("[data-ocr-language]");
if (languagesInput && languageChips.length) {
  const current = () =>
    languagesInput.value
      .split("+")
      .map((part) => part.trim())
      .filter(Boolean);

  const sync = () => {
    const active = current();
    for (const chip of languageChips) {
      const position = active.indexOf(chip.dataset.ocrLanguage);
      const on = position >= 0;
      chip.classList.toggle("badge-blue", on);
      chip.classList.toggle("badge-gray", !on);
      chip.setAttribute("aria-pressed", String(on));
      chip.title = on ? `Priorität ${position + 1} – zum Entfernen anklicken` : "Zum Hinzufügen anklicken";
    }
  };

  for (const chip of languageChips) {
    chip.addEventListener("click", () => {
      const list = current();
      const code = chip.dataset.ocrLanguage;
      const index = list.indexOf(code);
      if (index >= 0) {
        if (list.length === 1) {
          toast("Mindestens eine Sprache wird benötigt.", "warning");
          return;
        }
        list.splice(index, 1);
      } else {
        list.push(code);
      }
      languagesInput.value = list.join("+");
      // Für die Änderungserkennung (data-dirty-guard) wie eine Eingabe behandeln.
      languagesInput.dispatchEvent(new Event("input", { bubbles: true }));
      sync();
    });
  }
  languagesInput.addEventListener("input", sync);
  sync();
}

// ---------------------------------------------------------------------------------------------
// Quellen: Art umschalten
// ---------------------------------------------------------------------------------------------

const kindRadios = $$("[data-kind-radio]");
if (kindRadios.length) {
  const syncKind = () => {
    const kind = kindRadios.find((radio) => radio.checked)?.value;
    for (const block of $$("[data-kind-only]")) block.hidden = block.dataset.kindOnly !== kind;
  };
  for (const radio of kindRadios) radio.addEventListener("change", syncKind);
  syncKind();
}

// ---------------------------------------------------------------------------------------------
// Quellen: Ordnerauswahl (nur innerhalb der freigegebenen Verzeichnisse)
// ---------------------------------------------------------------------------------------------

const folderDialog = $("dialog[data-folder-dialog]");
const folderInput = $("[data-folder-input]");
if (folderDialog && folderInput) {
  const list = folderDialog.querySelector("[data-folder-list]");
  const pathLabel = folderDialog.querySelector("[data-folder-path]");
  const stats = folderDialog.querySelector("[data-folder-stats]");
  const upButton = folderDialog.querySelector("[data-folder-up]");
  const selectButton = folderDialog.querySelector("[data-folder-select]");
  const info = $("[data-folder-info]");
  const nameInput = $("#src-name");
  let state = null;
  let controller = null;

  const folderStats = (data) => {
    const parts = [];
    const dirs = data.directories.length;
    parts.push(`${formatNumber(dirs)}${dirs >= 500 ? "+" : ""} Unterordner`);
    const files = data.fileCount > 20000 ? `${formatNumber(20000)}+` : formatNumber(data.fileCount);
    parts.push(`${files} Datei(en) direkt im Ordner`);
    if (data.fileCount > 0) parts.push(`davon ${formatNumber(data.supportedCount)} unterstützt`);
    return parts.join(" · ");
  };

  function render(data, { autoEnter = false, notice = null } = {}) {
    state = data;
    const roots = data.roots ?? [];
    if (autoEnter && !data.path && data.directories.length === 1 && data.directories[0].exists) {
      browse(data.directories[0].path);
      return;
    }
    pathLabel.textContent = data.path ?? "Freigegebene Verzeichnisse";
    pathLabel.title = data.path ?? "";
    upButton.disabled = !data.path || (!data.parent && roots.length <= 1);
    selectButton.disabled = !data.path;

    if (data.directories.length === 0) {
      list.innerHTML = `<li role="none" class="muted px-3 py-2 text-sm">${
        data.path
          ? "Keine Unterordner – dieser Ordner kann direkt verwendet werden."
          : "Es sind keine Quellverzeichnisse freigegeben. Binden Sie Ordner per Docker-Mount unter dem Quellverzeichnis ein (siehe Anleitung)."
      }</li>`;
    } else {
      list.innerHTML = data.directories
        .map(
          (dir) => `<li role="none"><button type="button" role="option" aria-selected="false" class="flex w-full items-center gap-2 px-3 py-2 text-left text-sm hover:bg-slate-50 focus-visible:bg-slate-100 focus-visible:outline-none disabled:cursor-not-allowed disabled:opacity-60 dark:hover:bg-slate-800 dark:focus-visible:bg-slate-800" data-path="${escapeHtml(dir.path)}"${dir.exists ? "" : " disabled"}>
            <i class="fa-solid ${data.path ? "fa-folder" : "fa-hard-drive"} text-amber-500"></i>
            <span class="min-w-0 flex-1 truncate${data.path ? "" : " font-mono"}" title="${escapeHtml(dir.path)}">${escapeHtml(dir.name)}</span>
            ${dir.exists ? `<i class="fa-solid fa-chevron-right muted text-xs"></i>` : `<span class="badge badge-yellow">fehlt</span>`}
          </button></li>`,
        )
        .join("");
    }
    stats.textContent = notice ?? (data.path ? folderStats(data) : "Ordner anklicken, um ihn zu öffnen. Weitere Verzeichnisse werden per Docker-Mount freigegeben.");
    stats.classList.toggle("text-red-700", Boolean(notice));
    list.querySelector("button:not([disabled])")?.focus({ preventScroll: true });
  }

  async function browse(path, { autoEnter = false, fallback = false } = {}) {
    controller?.abort();
    controller = new AbortController();
    list.setAttribute("aria-busy", "true");
    list.innerHTML = `<li role="none" class="muted px-3 py-2 text-sm"><i class="fa-solid fa-circle-notch fa-spin mr-1"></i>Lade …</li>`;
    try {
      const query = path ? `?path=${encodeURIComponent(path)}` : "";
      render(await api(`/api/sources/browse${query}`, { signal: controller.signal }), { autoEnter });
    } catch (error) {
      if (error?.name === "AbortError") return;
      const message = error instanceof ApiError ? error.message : "Der Ordner konnte nicht gelesen werden.";
      if (fallback && path) {
        // Ungültiger/fremder Pfad im Eingabefeld: bei den freigegebenen Verzeichnissen beginnen.
        try {
          render(await api("/api/sources/browse", { signal: controller.signal }), { notice: `„${path}“: ${message}` });
          return;
        } catch {
          // unten anzeigen
        }
      }
      state = { path: path || null, parent: null, roots: state?.roots ?? [], directories: [] };
      pathLabel.textContent = path || "–";
      upButton.disabled = false;
      selectButton.disabled = true;
      list.innerHTML = `<li role="none" class="px-3 py-2 text-sm text-red-700 dark:text-red-300"><i class="fa-solid fa-circle-exclamation mr-1"></i>${escapeHtml(message)}</li>`;
      stats.textContent = "";
    } finally {
      list.removeAttribute("aria-busy");
    }
  }

  function goUp() {
    if (upButton.disabled || !state) return;
    browse(state.parent ?? "", { autoEnter: false });
  }

  $("[data-folder-browse]")?.addEventListener("click", () => {
    folderDialog.showModal();
    const value = folderInput.value.trim();
    browse(value, { autoEnter: !value, fallback: Boolean(value) });
  });

  list.addEventListener("click", (event) => {
    const button = event.target.closest("button[data-path]");
    if (button && !button.disabled) browse(button.dataset.path);
  });

  list.addEventListener("keydown", (event) => {
    if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
    const buttons = [...list.querySelectorAll("button[data-path]:not([disabled])")];
    if (!buttons.length) return;
    event.preventDefault();
    const index = buttons.indexOf(document.activeElement);
    const next = event.key === "ArrowDown" ? Math.min(buttons.length - 1, index + 1) : Math.max(0, index - 1);
    buttons[next].focus();
  });

  folderDialog.addEventListener("keydown", (event) => {
    if (event.key === "Backspace" && !event.target.matches("input, textarea")) {
      event.preventDefault();
      goUp();
    }
  });

  upButton.addEventListener("click", goUp);

  selectButton.addEventListener("click", () => {
    if (!state?.path) return;
    folderInput.value = state.path;
    folderInput.dispatchEvent(new Event("input", { bubbles: true }));
    if (nameInput && !nameInput.value.trim()) {
      const segment = state.path.replace(/[\\/]+$/, "").split(/[\\/]/).pop();
      if (segment) nameInput.value = segment;
    }
    if (info) info.textContent = `Ausgewählt: ${state.path} – ${folderStats(state)}.`;
    folderDialog.close();
    folderInput.focus();
  });

  for (const button of folderDialog.querySelectorAll("[data-folder-close]")) {
    button.addEventListener("click", () => folderDialog.close());
  }
  // Klick auf den abgedunkelten Hintergrund schließt den Dialog.
  folderDialog.addEventListener("click", (event) => {
    if (event.target === folderDialog) folderDialog.close();
  });
  folderDialog.addEventListener("close", () => controller?.abort());
}

// ---------------------------------------------------------------------------------------------
// Quellen: Liste während laufender Scans automatisch aktualisieren
// ---------------------------------------------------------------------------------------------

const liveSources = $("[data-live-sources]");
if (liveSources) {
  const scanning = () => liveSources.querySelector('a[href="/Processing"].badge') !== null;
  let skipped = 0;
  let stop = null;

  const refresh = async () => {
    // Nicht unter dem Mauszeiger/Fokus austauschen – spätestens beim dritten Versuch aber doch.
    const focused = liveSources.contains(document.activeElement) && document.activeElement !== liveSources;
    if ((focused || liveSources.querySelector('[data-busy="1"]')) && skipped++ < 3) return;
    skipped = 0;
    const response = await fetch(location.pathname + location.search, { credentials: "same-origin", headers: { Accept: "text/html" } });
    if (!response.ok || response.redirected) return;
    const fresh = new DOMParser().parseFromString(await response.text(), "text/html").querySelector("[data-live-sources]");
    if (!fresh) return;
    liveSources.innerHTML = fresh.innerHTML;
    if (!scanning()) {
      stop?.();
      stop = null;
      toast("Scan abgeschlossen – neue Dateien werden jetzt verarbeitet.", "success", {
        action: { label: "Zur Verarbeitung", href: "/Processing" },
      });
    }
  };

  if (scanning()) stop = poll(refresh, 5000, { immediate: false });
}

// ---------------------------------------------------------------------------------------------
// KI-Modelle: Downloads live verfolgen
// ---------------------------------------------------------------------------------------------

const pullsCard = $("[data-pulls-card]");
const pullsList = pullsCard?.querySelector("[data-pulls]");
if (pullsCard && pullsList) {
  const active = new Set(readJsonScript("pulls-initial", []));
  const finished = [];
  const selects = $$("select").filter((select) => select.closest("form")?.action.includes("handler=Select"));
  const initialSelection = selects.map((select) => select.value).join("|");
  let stop = null;

  const rowFor = (model) => {
    let row = [...pullsList.querySelectorAll("[data-pull]")].find((item) => item.dataset.pull === model);
    if (!row) {
      row = document.createElement("li");
      row.dataset.pull = model;
      row.innerHTML = `<div class="flex items-center justify-between gap-2 text-sm"><span class="font-medium"></span><span class="muted" data-pull-status></span></div>
        <div class="progress mt-1"><span style="width:0%" data-pull-bar></span></div>`;
      row.querySelector(".font-medium").textContent = model;
      pullsList.prepend(row);
    }
    return row;
  };

  const renderPull = (pull) => {
    const row = rowFor(pull.model);
    const status = row.querySelector("[data-pull-status]");
    const bar = row.querySelector("[data-pull-bar]");
    let text = pull.error ?? pull.status ?? "";
    if (!pull.done && pull.total > 0 && pull.completed != null) text += ` · ${formatBytes(pull.completed)} von ${formatBytes(pull.total)}`;
    if (!pull.done && pull.percent != null) text += ` · ${formatNumber(pull.percent)} %`;
    status.textContent = text;
    status.className = pull.error ? "text-red-600 dark:text-red-400" : pull.done ? "text-green-700 dark:text-green-300" : "muted";
    bar.style.width = `${Math.max(0, Math.min(100, pull.done && !pull.error ? 100 : (pull.percent ?? 0)))}%`;
    bar.classList.toggle("bg-rose-500", Boolean(pull.error));
    bar.classList.toggle("bg-emerald-500", pull.done && !pull.error);
  };

  const complete = () => {
    const names = finished.map((model) => `„${model}“`).join(", ");
    const message = `${finished.length === 1 ? "Modell" : "Modelle"} ${names} heruntergeladen – jetzt in der Modellauswahl verfügbar.`;
    const dirty = selects.map((select) => select.value).join("|") !== initialSelection;
    if (!dirty) {
      flashAfterReload(message, "success");
      location.reload();
      return;
    }
    toast(message, "success", { timeout: 0, action: { label: "Seite neu laden", onClick: () => location.reload() } });
  };

  const refresh = async () => {
    const pulls = await api("/api/models/pulls");
    for (const pull of pulls) {
      const known = active.has(pull.model) || [...pullsList.querySelectorAll("[data-pull]")].some((item) => item.dataset.pull === pull.model);
      if (!pull.done) active.add(pull.model);
      if (known || !pull.done) renderPull(pull);
      if (pull.done && active.delete(pull.model)) {
        if (pull.error) toast(`Download von „${pull.model}“ fehlgeschlagen: ${pull.error}`, "error", { timeout: 0 });
        else finished.push(pull.model);
      }
    }
    pullsCard.classList.toggle("hidden", pullsList.children.length === 0);
    if (active.size === 0) {
      stop?.();
      stop = null;
      if (finished.length) complete();
    }
  };

  if (active.size > 0) stop = poll(() => refresh().catch(() => {}), 2000);
}

// ---------------------------------------------------------------------------------------------
// Benutzer: sichere Passwörter erzeugen und Wiederholung prüfen
// ---------------------------------------------------------------------------------------------

// Ohne leicht verwechselbare Zeichen (0/O, 1/l/I) – gut abzutippen, ~5,8 Bit je Zeichen.
const PASSWORD_ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

function generatePassword(groups = 4, groupLength = 5) {
  const needed = groups * groupLength;
  const limit = 256 - (256 % PASSWORD_ALPHABET.length); // ohne Modulo-Verzerrung
  for (;;) {
    let chars = "";
    while (chars.length < needed) {
      for (const byte of crypto.getRandomValues(new Uint8Array(needed * 2))) {
        if (byte < limit && chars.length < needed) chars += PASSWORD_ALPHABET[byte % PASSWORD_ALPHABET.length];
      }
    }
    if (new Set(chars).size >= 8) return chars.match(new RegExp(`.{${groupLength}}`, "g")).join("-");
  }
}

for (const group of $$("[data-password-group]")) {
  const password = group.querySelector("[data-password]");
  const confirm = group.querySelector("[data-password-confirm]");
  const generate = group.querySelector("[data-password-generate]");
  if (!password || !confirm) continue;
  let mismatch = null;

  const check = () => {
    const bad = confirm.value.length > 0 && confirm.value !== password.value;
    confirm.setAttribute("aria-invalid", String(bad));
    if (bad && !mismatch) {
      mismatch = document.createElement("p");
      mismatch.className = "field-error";
      mismatch.setAttribute("role", "status");
      mismatch.textContent = "Die Passwörter stimmen nicht überein.";
      confirm.after(mismatch);
    } else if (!bad && mismatch) {
      mismatch.remove();
      mismatch = null;
    }
    return !bad;
  };

  password.addEventListener("input", check);
  confirm.addEventListener("input", check);

  generate?.addEventListener("click", async () => {
    const value = generatePassword();
    password.value = value;
    confirm.value = value;
    // Erzeugte Passwörter sichtbar machen, damit sie weitergegeben werden können.
    password.type = "text";
    confirm.type = "text";
    check();
    password.dispatchEvent(new Event("input", { bubbles: true }));
    const copied = await copyText(value);
    toast(copied ? "Sicheres Passwort erzeugt und in die Zwischenablage kopiert." : "Sicheres Passwort erzeugt – bitte notieren.", "success");
    password.focus();
    password.select();
  });

  group.closest("form")?.addEventListener("submit", (event) => {
    if (confirm.value && !check()) {
      event.preventDefault();
      confirm.focus();
    }
  });
}

// ---------------------------------------------------------------------------------------------
// System: Belegung der Speicherorte ermitteln
// ---------------------------------------------------------------------------------------------

const dirSizes = $("[data-dir-sizes]");
if (dirSizes) {
  dirSizes.addEventListener("click", async () => {
    const restore = setBusy(dirSizes, dirSizes.dataset.busyLabel);
    try {
      const sizes = await api(pageUrl("handler=DirectorySizes"));
      let incomplete = false;
      for (const size of sizes) {
        const cell = $$("[data-dir-size]").find((element) => element.dataset.dirSize === size.key);
        if (!cell) continue;
        const prefix = size.complete ? "" : "≥ ";
        incomplete ||= !size.complete;
        cell.innerHTML = `${prefix}${escapeHtml(formatBytes(size.bytes))}<span class="muted block text-xs">${prefix}${escapeHtml(formatNumber(size.files))} Datei(en)</span>`;
        cell.title = size.complete ? "" : "Zählung nach 15 Sekunden abgebrochen – die tatsächliche Belegung ist größer.";
      }
      const total = $$("[data-dir-size]").find((element) => element.dataset.dirSize === "data");
      if (total) {
        const prefix = incomplete ? "≥ " : "";
        const bytes = sizes.reduce((sum, size) => sum + size.bytes, 0);
        const files = sizes.reduce((sum, size) => sum + size.files, 0);
        total.innerHTML = `${prefix}${escapeHtml(formatBytes(bytes))}<span class="muted block text-xs">Summe · ${escapeHtml(formatNumber(files))} Datei(en)</span>`;
        total.title = "Summe der darunter aufgeführten Bereiche";
      }
      if (incomplete) toast("Einige Ordner sind sehr groß – die Zählung wurde nach 15 Sekunden abgebrochen (≥ = mindestens).", "info");
    } catch (error) {
      toastError(error, "Belegung konnte nicht ermittelt werden");
    } finally {
      restore();
    }
  });
}
