// Globales Verhalten für alle Seiten des Hauptlayouts: Navigation, Farbschema, Live-Status, Upload per
// Dateiauswahl oder Drag & Drop, Bestätigungsdialoge, Tastenkürzel und generische data-*-Hooks.
// Seitenmodule importieren nur core.js (siehe Hinweis dort).
import {
  $,
  $$,
  ApiError,
  api,
  copyText,
  csrfToken,
  debounce,
  dialogs,
  escapeHtml,
  formatBytes,
  formatNumber,
  isEditor,
  isAdmin,
  isTypingTarget,
  poll,
  registerShortcut,
  setBusy,
  shortcuts,
  takeFlash,
  toast,
  toastError,
  updateSuggestions,
} from "./core.js";

const root = document.documentElement;

const flash = takeFlash();
if (flash?.message) toast(flash.message, flash.type ?? "success");

// ---------------------------------------------------------------------------------------------
// Seitenleiste (mobil)
// ---------------------------------------------------------------------------------------------

const sidebar = $("#sidebar");
const sidebarBackdrop = $("#sidebar-backdrop");

function setSidebar(open) {
  if (!sidebar) return;
  sidebar.classList.toggle("-translate-x-full", !open);
  if (sidebarBackdrop) sidebarBackdrop.hidden = !open;
  $("#sidebar-open")?.setAttribute("aria-expanded", String(open));
  if (open) sidebar.querySelector("a")?.focus({ preventScroll: true });
}

$("#sidebar-open")?.addEventListener("click", () => setSidebar(true));
sidebarBackdrop?.addEventListener("click", () => setSidebar(false));
document.addEventListener("keydown", (event) => {
  if (event.key === "Escape" && sidebarBackdrop && !sidebarBackdrop.hidden) setSidebar(false);
});

// ---------------------------------------------------------------------------------------------
// Farbschema
// ---------------------------------------------------------------------------------------------

const THEMES = ["system", "light", "dark"];
const THEME_LABELS = { system: "Wie das Betriebssystem", light: "Hell", dark: "Dunkel" };
const THEME_ICONS = { system: "fa-circle-half-stroke", light: "fa-sun", dark: "fa-moon" };
const darkQuery = window.matchMedia?.("(prefers-color-scheme: dark)");

function applyTheme(theme) {
  root.dataset.theme = theme;
  root.classList.toggle("dark", theme === "dark" || (theme === "system" && !!darkQuery?.matches));
  try {
    localStorage.setItem("dms-theme", theme);
  } catch {
    // privater Modus
  }
  const toggle = $("#theme-toggle");
  if (toggle) {
    toggle.querySelector("i")?.setAttribute("class", `fa-solid ${THEME_ICONS[theme] ?? THEME_ICONS.system}`);
    toggle.title = `Farbschema: ${THEME_LABELS[theme]} (klicken zum Wechseln)`;
  }
}

applyTheme(THEMES.includes(root.dataset.theme) ? root.dataset.theme : "system");
darkQuery?.addEventListener?.("change", () => {
  if (root.dataset.theme === "system") applyTheme("system");
});

$("#theme-toggle")?.addEventListener("click", async () => {
  const current = THEMES.indexOf(root.dataset.theme);
  const next = THEMES[(current + 1) % THEMES.length];
  applyTheme(next);
  toast(`Farbschema: ${THEME_LABELS[next]}`, "info", { timeout: 1800 });
  if (root.dataset.themeSource === "server") {
    try {
      await api("/api/me/theme", { method: "POST", body: { theme: next } });
    } catch (error) {
      toastError(error, "Farbschema konnte nicht gespeichert werden");
    }
  }
});

// Profilseite: gewähltes Farbschema sofort lokal spiegeln (Server setzt es beim nächsten Seitenaufbau ohnehin).
document.addEventListener("submit", (event) => {
  const select = event.target.querySelector?.('select[name$="Theme"]');
  if (select && event.target.querySelector("[data-theme-save]") && THEMES.includes(select.value)) applyTheme(select.value);
});

// ---------------------------------------------------------------------------------------------
// Live-Status im Seitenkopf (Worker, Warteschlange, Posteingang)
// ---------------------------------------------------------------------------------------------

const indicator = $("#live-indicator");
const DOT_COLORS = ["text-slate-400", "text-emerald-500", "text-amber-500", "text-rose-500", "text-sky-500", "animate-pulse"];

function setIndicator(color, text, title, pulse = false) {
  if (!indicator) return;
  const dot = indicator.querySelector('[data-live="worker-dot"]');
  dot?.classList.remove(...DOT_COLORS);
  dot?.classList.add(color);
  if (pulse) dot?.classList.add("animate-pulse");
  const activity = indicator.querySelector('[data-live="activity"]');
  if (activity) activity.textContent = text;
  indicator.title = title;
}

let summaryAuthLost = false;

async function refreshSummary() {
  if (summaryAuthLost) return;
  let summary;
  try {
    summary = await api("/api/monitor/summary");
  } catch (error) {
    if (error instanceof ApiError && error.status === 401) {
      summaryAuthLost = true;
      setIndicator("text-slate-400", "Abgemeldet", "Sitzung abgelaufen");
      toastError(error);
    } else setIndicator("text-slate-400", "Keine Verbindung", "Der Server ist derzeit nicht erreichbar.");
    return;
  }
  const active = summary.pending + summary.running;
  if (!summary.workerOnline)
    setIndicator("text-rose-500", "Worker offline", "Kein Worker aktiv – Import, OCR und KI-Analyse ruhen. Details unter „Verarbeitung“.");
  else if (summary.paused)
    setIndicator("text-amber-500", active ? `Pausiert · ${formatNumber(active)} wartend` : "Pausiert", "Die Verarbeitung ist pausiert.");
  else if (active > 0)
    setIndicator("text-sky-500", `Verarbeite · ${formatNumber(active)}`, `${formatNumber(summary.running)} laufend, ${formatNumber(summary.pending)} wartend`, true);
  else if (summary.failed > 0)
    setIndicator("text-amber-500", `Bereit · ${formatNumber(summary.failed)} Fehler`, "Einige Jobs sind fehlgeschlagen – Details unter „Verarbeitung“.");
  else setIndicator("text-emerald-500", "Bereit", "Worker aktiv, keine offenen Aufgaben.");

  const inbox = $('[data-live="inbox"]');
  if (inbox) {
    inbox.hidden = summary.inbox <= 0;
    inbox.textContent = formatNumber(summary.inbox);
    inbox.title = `${formatNumber(summary.inbox)} Dokumente zu prüfen`;
  }
  const queue = $('[data-live="queue"]');
  if (queue) {
    const failedOnly = active === 0 && summary.failed > 0;
    queue.hidden = active === 0 && summary.failed === 0;
    queue.textContent = failedOnly ? formatNumber(summary.failed) : formatNumber(active);
    queue.classList.toggle("badge-red", failedOnly);
    queue.classList.toggle("badge-gray", !failedOnly);
    queue.title = failedOnly ? `${formatNumber(summary.failed)} fehlgeschlagene Jobs` : `${formatNumber(active)} offene Jobs`;
  }
  for (const element of $$('[data-live="pending-count"]')) element.textContent = formatNumber(summary.processing ?? active);
  document.dispatchEvent(new CustomEvent("dms:summary", { detail: summary }));
}

if (indicator || $('[data-live="inbox"]')) poll(refreshSummary, 10000);

// ---------------------------------------------------------------------------------------------
// Upload (Dateiauswahl, Drag & Drop inkl. Ordnern)
// ---------------------------------------------------------------------------------------------

const uploadInput = $("#upload-input");
const uploadPanel = $("#upload-panel");
const uploadList = uploadPanel?.querySelector("[data-upload-list]");
const dropOverlay = $("#drop-overlay");
const UPLOAD_CONCURRENCY = 3;
const uploadQueue = [];
const uploadStats = { total: 0, finished: 0, imported: 0, duplicates: 0, failed: 0 };
let uploadsActive = 0;

const OUTCOME_STYLE = {
  Imported: "badge-green",
  NewVersion: "badge-green",
  Restored: "badge-green",
  Duplicate: "badge-gray",
  Unchanged: "badge-gray",
  Moved: "badge-blue",
  Skipped: "badge-yellow",
  Rejected: "badge-red",
};

const IGNORED_FILES = /^(\.|~\$)|^(thumbs\.db|desktop\.ini)$/i;

function updateUploadTitle() {
  const title = uploadPanel?.querySelector(".card-title");
  if (!title) return;
  const running = uploadStats.finished < uploadStats.total;
  title.innerHTML = running
    ? `<i class="fa-solid fa-circle-notch fa-spin mr-1"></i> Uploads · ${formatNumber(uploadStats.finished)} / ${formatNumber(uploadStats.total)}`
    : `<i class="fa-solid fa-cloud-arrow-up mr-1"></i> Uploads · ${formatNumber(uploadStats.total)} fertig`;
}

function renderUploadItem(file) {
  const item = document.createElement("li");
  item.className = "px-4 py-2.5";
  item.innerHTML = `<div class="flex items-center gap-2">
      <i class="fa-regular fa-file muted"></i>
      <span class="min-w-0 flex-1 truncate" data-name></span>
      <span class="muted shrink-0 text-xs" data-state>wartet</span>
    </div>
    <div class="progress mt-1.5 h-1" data-progress><span style="width:0%"></span></div>`;
  const name = item.querySelector("[data-name]");
  name.textContent = file.name;
  name.title = `${file.webkitRelativePath || file.name} (${formatBytes(file.size)})`;
  uploadList?.append(item);
  return item;
}

function finishUploadItem(item, { outcome, label, message, documentId, success }) {
  const state = item.querySelector("[data-state]");
  item.querySelector("[data-progress]")?.remove();
  const badge = document.createElement("span");
  badge.className = `badge ${OUTCOME_STYLE[outcome] ?? (success ? "badge-green" : "badge-red")}`;
  badge.textContent = label || outcome || (success ? "OK" : "Fehler");
  state.replaceChildren(badge);
  if (documentId) {
    const link = document.createElement("a");
    link.href = `/Documents/${documentId}`;
    link.className = "ml-1 text-brand-600 hover:underline dark:text-brand-300";
    link.title = "Dokument öffnen";
    link.innerHTML = '<i class="fa-solid fa-arrow-up-right-from-square"></i>';
    state.append(link);
  }
  if (message && (!success || outcome === "Skipped" || outcome === "Rejected")) {
    const hint = document.createElement("div");
    hint.className = `mt-1 text-xs ${success ? "muted" : "text-rose-600 dark:text-rose-400"}`;
    hint.textContent = message;
    item.append(hint);
  }
  item.querySelector(".fa-file")?.setAttribute("class", success ? "fa-solid fa-file-circle-check text-emerald-500" : "fa-solid fa-file-circle-exclamation text-rose-500");
}

function uploadOne({ file, item }) {
  return new Promise((resolve) => {
    const state = item.querySelector("[data-state]");
    const bar = item.querySelector("[data-progress] > span");
    const xhr = new XMLHttpRequest();
    const form = new FormData();
    form.append("files", file, file.name);
    xhr.open("POST", "/api/documents/upload");
    xhr.setRequestHeader("RequestVerificationToken", csrfToken());
    xhr.setRequestHeader("Accept", "application/json");
    xhr.upload.addEventListener("progress", (event) => {
      if (!event.lengthComputable) return;
      const percent = Math.round((event.loaded / event.total) * 100);
      if (bar) bar.style.width = `${percent}%`;
      state.textContent = percent >= 100 ? "wird übernommen …" : `${percent} %`;
    });
    const fail = (message) => {
      finishUploadItem(item, { outcome: "Rejected", label: "Fehler", message, success: false });
      resolve({ success: false });
    };
    xhr.addEventListener("load", () => {
      let body = null;
      try {
        body = JSON.parse(xhr.responseText || "null");
      } catch {
        body = null;
      }
      if (xhr.status >= 200 && xhr.status < 300 && Array.isArray(body) && body.length) {
        const result = body[0];
        finishUploadItem(item, result);
        resolve(result);
      } else if (xhr.status === 401) fail("Sitzung abgelaufen – bitte neu anmelden.");
      else if (xhr.status === 403) fail("Keine Berechtigung zum Hochladen.");
      else fail(body?.detail || body?.title || `Upload fehlgeschlagen (${xhr.status}).`);
    });
    xhr.addEventListener("error", () => fail("Netzwerkfehler – Server nicht erreichbar."));
    xhr.addEventListener("abort", () => fail("Abgebrochen."));
    state.textContent = "0 %";
    xhr.send(form);
  });
}

function pumpUploads() {
  while (uploadsActive < UPLOAD_CONCURRENCY && uploadQueue.length) {
    const next = uploadQueue.shift();
    uploadsActive++;
    uploadOne(next).then((result) => {
      uploadsActive--;
      uploadStats.finished++;
      if (!result.success) uploadStats.failed++;
      else if (["Imported", "NewVersion", "Restored"].includes(result.outcome)) uploadStats.imported++;
      else if (["Duplicate", "Unchanged"].includes(result.outcome)) uploadStats.duplicates++;
      updateUploadTitle();
      if (uploadStats.finished === uploadStats.total) uploadsCompleted();
      else pumpUploads();
    });
  }
}

function uploadsCompleted() {
  const { total, imported, duplicates, failed } = uploadStats;
  const parts = [];
  if (imported) parts.push(`${formatNumber(imported)} neu`);
  if (duplicates) parts.push(`${formatNumber(duplicates)} bereits vorhanden`);
  if (failed) parts.push(`${formatNumber(failed)} fehlgeschlagen`);
  const listPage = /^\/(Inbox|Documents\/?$|Documents\/Index|$)/i.test(location.pathname);
  toast(`${formatNumber(total)} Datei${total === 1 ? "" : "en"} hochgeladen${parts.length ? `: ${parts.join(", ")}` : ""}. ${imported ? "Die Verarbeitung (Text, OCR, KI) läuft im Hintergrund." : ""}`, failed ? "warning" : "success", {
    action: listPage ? { label: "Liste aktualisieren", onClick: () => location.reload() } : imported ? { label: "Zum Posteingang", href: "/Inbox" } : undefined,
  });
  document.dispatchEvent(new CustomEvent("dms:uploaded", { detail: { ...uploadStats } }));
  refreshSummary();
}

async function enqueueUploads(files) {
  if (!isEditor() || !uploadPanel) {
    toast("Zum Hochladen fehlt die Berechtigung (Rolle „Benutzer“ oder „Administrator“ erforderlich).", "warning");
    return;
  }
  const accepted = files.filter((file) => !IGNORED_FILES.test(file.name));
  if (!accepted.length) {
    toast("Keine hochladbaren Dateien gefunden.", "warning");
    return;
  }
  if (accepted.length > 100) {
    const totalBytes = accepted.reduce((sum, file) => sum + file.size, 0);
    const ok = await dialogs.confirm({
      title: `${formatNumber(accepted.length)} Dateien hochladen?`,
      message: `Insgesamt ${formatBytes(totalBytes)}. Für große Bestände ist ein eingebundener Ordner (Einstellungen → Quellen) meist besser geeignet, da die Dateien dann nicht kopiert werden.`,
      confirmLabel: "Hochladen",
      icon: "fa-cloud-arrow-up",
    });
    if (!ok) return;
  }
  if (uploadStats.finished === uploadStats.total) {
    // neue Runde: abgeschlossene Einträge entfernen
    uploadList?.replaceChildren();
    Object.assign(uploadStats, { total: 0, finished: 0, imported: 0, duplicates: 0, failed: 0 });
  }
  uploadPanel.hidden = false;
  for (const file of accepted) {
    uploadQueue.push({ file, item: renderUploadItem(file) });
    uploadStats.total++;
  }
  updateUploadTitle();
  pumpUploads();
}

async function filesFromEntries(entries) {
  const files = [];
  const readEntries = (reader) => new Promise((resolve, reject) => reader.readEntries(resolve, reject));
  const fileOf = (entry) => new Promise((resolve, reject) => entry.file(resolve, reject));
  async function walk(entry) {
    if (files.length >= 10000) return;
    if (entry.isFile) {
      try {
        files.push(await fileOf(entry));
      } catch {
        // nicht lesbare Datei überspringen
      }
    } else if (entry.isDirectory) {
      const reader = entry.createReader();
      let batch;
      do {
        batch = await readEntries(reader);
        for (const child of batch) await walk(child);
      } while (batch.length);
    }
  }
  for (const entry of entries) await walk(entry);
  return files;
}

document.addEventListener("click", (event) => {
  const trigger = event.target.closest("[data-upload-trigger]");
  if (!trigger) return;
  event.preventDefault();
  uploadInput?.click();
});

uploadInput?.addEventListener("change", () => {
  const files = Array.from(uploadInput.files ?? []);
  uploadInput.value = "";
  if (files.length) enqueueUploads(files);
});

uploadPanel?.querySelector("[data-upload-close]")?.addEventListener("click", () => {
  uploadPanel.hidden = true;
  if (uploadStats.finished === uploadStats.total) {
    uploadList?.replaceChildren();
    Object.assign(uploadStats, { total: 0, finished: 0, imported: 0, duplicates: 0, failed: 0 });
  }
});

const hasFiles = (event) => Array.from(event.dataTransfer?.types ?? []).includes("Files");
let dragDepth = 0;

window.addEventListener("dragenter", (event) => {
  if (!hasFiles(event)) return;
  event.preventDefault();
  dragDepth++;
  if (dropOverlay && isEditor()) dropOverlay.hidden = false;
});
window.addEventListener("dragover", (event) => {
  if (!hasFiles(event)) return;
  event.preventDefault();
  event.dataTransfer.dropEffect = dropOverlay && isEditor() ? "copy" : "none";
});
window.addEventListener("dragleave", (event) => {
  if (!hasFiles(event)) return;
  dragDepth = Math.max(0, dragDepth - 1);
  if (dragDepth === 0 && dropOverlay) dropOverlay.hidden = true;
});
window.addEventListener("drop", (event) => {
  if (!hasFiles(event)) return;
  // Ohne preventDefault würde der Browser die Datei öffnen und die Seite verlassen.
  event.preventDefault();
  dragDepth = 0;
  if (dropOverlay) dropOverlay.hidden = true;
  if (!dropOverlay) return;
  // DataTransfer ist nur synchron im Ereignis gültig – Einträge sofort sichern.
  const entries = Array.from(event.dataTransfer.items ?? [])
    .filter((item) => item.kind === "file")
    .map((item) => item.webkitGetAsEntry?.())
    .filter(Boolean);
  const plain = Array.from(event.dataTransfer.files ?? []);
  if (entries.some((entry) => entry.isDirectory)) filesFromEntries(entries).then(enqueueUploads);
  else enqueueUploads(plain);
});

window.addEventListener("beforeunload", (event) => {
  if (uploadsActive > 0 || uploadQueue.length > 0) {
    event.preventDefault();
    event.returnValue = "";
  }
});

// ---------------------------------------------------------------------------------------------
// Bestätigungen (data-confirm) – Capture-Phase, damit auch JS-Aktionen anderer Module abgefangen werden
// ---------------------------------------------------------------------------------------------

const DANGER_WORDS = /lösch|papierkorb|sperr|entfern|zurücksetzen|endgültig/i;

function confirmLabelFor(element) {
  if (element.dataset.confirmLabel) return element.dataset.confirmLabel;
  const text = element.textContent.trim();
  if (text && text.length <= 30) return text;
  const title = element.getAttribute("title");
  if (title && title.length <= 30) return title;
  return "Fortfahren";
}

document.addEventListener(
  "click",
  async (event) => {
    const element = event.target.closest?.("[data-confirm]");
    if (!element || element.dataset.confirmed === "1" || element.disabled) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    const message = element.dataset.confirm;
    const danger = element.classList.contains("btn-danger") || DANGER_WORDS.test(message);
    const ok = await dialogs.confirm({
      title: element.dataset.confirmTitle || (danger ? "Wirklich fortfahren?" : "Bitte bestätigen"),
      message,
      confirmLabel: confirmLabelFor(element),
      danger,
    });
    if (!ok || !element.isConnected) return;
    element.dataset.confirmed = "1";
    try {
      element.click();
    } finally {
      delete element.dataset.confirmed;
    }
  },
  true,
);

// ---------------------------------------------------------------------------------------------
// Formulare: Auto-Submit, Busy-Anzeige, Schutz vor Verlust ungespeicherter Änderungen
// ---------------------------------------------------------------------------------------------

document.addEventListener("change", (event) => {
  const target = event.target;
  if (!(target instanceof Element)) return;
  const form = target.form ?? target.closest("form");
  if (!form) return;
  if (target.hasAttribute("data-autosubmit") || (form.hasAttribute("data-autosubmit") && target.type !== "text" && target.type !== "search")) {
    // Seitenzahl zurücksetzen, wenn Filter/Sortierung wechseln
    const page = form.querySelector('input[name="page"]');
    if (page) page.value = "1";
    form.requestSubmit();
  }
});

const busyRestores = new Set();

document.addEventListener("submit", (event) => {
  if (event.defaultPrevented) return;
  const submitter = event.submitter;
  if (!submitter?.hasAttribute?.("data-busy-label")) return;
  // Erst nach dem Aufbau der Formulardaten deaktivieren, sonst fehlt name/value des Buttons.
  setTimeout(() => busyRestores.add(setBusy(submitter, submitter.dataset.busyLabel)), 0);
});

document.addEventListener("click", (event) => {
  const link = event.target.closest?.("a[download][data-busy-label]");
  if (!link || link.dataset.busy === "1") return;
  const label = link.innerHTML;
  link.dataset.busy = "1";
  link.innerHTML = `<i class="fa-solid fa-circle-notch fa-spin"></i><span>${escapeHtml(link.dataset.busyLabel)}</span>`;
  link.classList.add("pointer-events-none", "opacity-70");
  setTimeout(() => {
    link.innerHTML = label;
    link.classList.remove("pointer-events-none", "opacity-70");
    delete link.dataset.busy;
  }, 6000);
});

// Zurück-Navigation aus dem Cache: hängengebliebene Busy-Zustände zurücksetzen.
window.addEventListener("pageshow", (event) => {
  if (!event.persisted) return;
  for (const restore of busyRestores) restore();
  busyRestores.clear();
});

function serializeForm(form) {
  return JSON.stringify(
    Array.from(new FormData(form).entries())
      .filter(([key, value]) => key !== "__RequestVerificationToken" && !(value instanceof File))
      .map(([key, value]) => [key, String(value)]),
  );
}

for (const form of $$("form[data-dirty-guard]")) {
  const hint = form.querySelector("[data-dirty-hint]") ?? $("[data-dirty-hint]");
  const initial = serializeForm(form);
  let dirty = false;
  let submitting = false;
  const check = () => {
    dirty = serializeForm(form) !== initial;
    if (hint) hint.hidden = !dirty;
  };
  form.addEventListener("input", check);
  form.addEventListener("change", check);
  form.addEventListener("submit", () => (submitting = true));
  window.addEventListener("beforeunload", (event) => {
    if (dirty && !submitting) {
      event.preventDefault();
      event.returnValue = "";
    }
  });
}

// ---------------------------------------------------------------------------------------------
// Kleine generische Helfer: Kopieren, Menüs, ausklappbare Tabellenzeilen, Vorschauen, Auswahl
// ---------------------------------------------------------------------------------------------

document.addEventListener("click", async (event) => {
  const button = event.target.closest?.("[data-copy]");
  if (!button) return;
  event.preventDefault();
  const text = button.dataset.copy || $(button.dataset.copyTarget || "")?.textContent || "";
  if (!text) return;
  const ok = await copyText(text.trim());
  toast(ok ? "In die Zwischenablage kopiert." : "Kopieren nicht möglich – bitte manuell markieren.", ok ? "success" : "warning", { timeout: 2000 });
});

// Gespeicherte Suche löschen (Startseite und Dokumentliste)
document.addEventListener("click", async (event) => {
  const button = event.target.closest?.("[data-delete-search]");
  if (!button) return;
  event.preventDefault();
  event.stopPropagation();
  const ok = await dialogs.confirm({
    title: "Gespeicherte Suche löschen",
    message: `„${button.dataset.name ?? "Suche"}“ wird entfernt. Die Dokumente selbst bleiben unverändert.`,
    confirmLabel: "Löschen",
    danger: true,
  });
  if (!ok) return;
  try {
    await api(`/api/searches/${button.dataset.deleteSearch}`, { method: "DELETE" });
    const item = button.closest("[data-saved-search]");
    const container = item?.parentElement;
    item?.remove();
    if (container && !container.querySelector("[data-saved-search]")) location.reload();
    toast("Gespeicherte Suche gelöscht.", "success", { timeout: 2500 });
  } catch (error) {
    toastError(error, "Löschen fehlgeschlagen");
  }
});

function closeMenus(except) {
  for (const list of $$("[data-menu-list]")) {
    if (list === except || list.classList.contains("hidden")) continue;
    list.classList.add("hidden");
    list.closest("[data-menu]")?.querySelector("[data-menu-button]")?.setAttribute("aria-expanded", "false");
  }
}

document.addEventListener("click", (event) => {
  const button = event.target.closest?.("[data-menu-button]");
  if (button) {
    const list = button.closest("[data-menu]")?.querySelector("[data-menu-list]");
    if (!list) return;
    const open = list.classList.contains("hidden");
    closeMenus(list);
    list.classList.toggle("hidden", !open);
    button.setAttribute("aria-expanded", String(open));
    if (open) list.querySelector("a, button:not([disabled])")?.focus({ preventScroll: true });
    return;
  }
  const insideList = event.target.closest?.("[data-menu-list]");
  if (!insideList || event.target.closest("a, button")) closeMenus(null);
});

document.addEventListener("keydown", (event) => {
  if (event.key !== "Escape") return;
  const open = $$("[data-menu-list]").find((list) => !list.classList.contains("hidden"));
  if (!open) return;
  closeMenus(null);
  open.closest("[data-menu]")?.querySelector("[data-menu-button]")?.focus();
});

document.addEventListener("click", (event) => {
  const button = event.target.closest?.("[data-toggle-row]");
  if (!button) return;
  const row = document.getElementById(button.dataset.toggleRow);
  if (!row) return;
  row.hidden = !row.hidden;
  button.setAttribute("aria-expanded", String(!row.hidden));
  if (!row.hidden) row.querySelector("input:not([type=hidden]):not([disabled]), select, textarea")?.focus();
});

// Katalog: Symbol- und Farbvorschau
document.addEventListener("input", (event) => {
  const target = event.target;
  if (!(target instanceof Element)) return;
  if (target.matches("[data-icon-input]")) {
    const icon = target.parentElement?.querySelector("[data-icon-preview] i") ?? target.form?.querySelector("[data-icon-preview] i");
    if (icon && /^fa-[a-z0-9-]{1,40}$/.test(target.value.trim())) icon.className = `fa-solid ${target.value.trim()}`;
  } else if (target.matches("[data-color-input]")) {
    const preview = target.form?.querySelector("[data-icon-preview]");
    if (preview && /^#[0-9a-f]{6}$/i.test(target.value)) {
      preview.style.backgroundColor = `${target.value}1f`;
      preview.style.color = target.value;
    }
  }
});

// Tabellen mit Auswahl (Steuerübersicht): Zähler, "alle auswählen", Shift-Klick für Bereiche
for (const form of $$("form[data-selection-form]")) {
  const rows = () => $$("[data-row-select]", form);
  const all = form.querySelector("[data-select-all-rows]");
  const count = form.querySelector("[data-selection-count]");
  let last = null;
  const update = () => {
    const boxes = rows();
    const selected = boxes.filter((box) => box.checked).length;
    if (count) count.textContent = `${formatNumber(selected)} ausgewählt`;
    for (const button of $$("[data-requires-selection]", form)) button.disabled = selected === 0;
    if (all) {
      all.checked = selected > 0 && selected === boxes.length;
      all.indeterminate = selected > 0 && selected < boxes.length;
    }
  };
  form.addEventListener("click", (event) => {
    const box = event.target.closest?.("[data-row-select]");
    if (!box) return;
    if (event.shiftKey && last && last !== box) {
      const boxes = rows();
      const [from, to] = [boxes.indexOf(last), boxes.indexOf(box)].sort((a, b) => a - b);
      for (const other of boxes.slice(from, to + 1)) other.checked = box.checked;
    }
    last = box;
  });
  form.addEventListener("change", (event) => {
    if (event.target === all) for (const box of rows()) box.checked = all.checked;
    update();
  });
  update();
}

// Vorschlagslisten für Absender und Tags (auch für später eingefügte Felder)
const suggestHandlers = new WeakMap();
function scheduleSuggest(input, immediate = false) {
  let handler = suggestHandlers.get(input);
  if (!handler) {
    handler = debounce(() => updateSuggestions(input), 200);
    suggestHandlers.set(input, handler);
  }
  if (immediate) updateSuggestions(input);
  else handler();
}
document.addEventListener("input", (event) => {
  const input = event.target.closest?.("[data-tag-suggest], [data-correspondent-suggest]");
  if (input) scheduleSuggest(input);
});
document.addEventListener("focusin", (event) => {
  const input = event.target.closest?.("[data-tag-suggest], [data-correspondent-suggest]");
  if (input && !input.dataset.suggestLoaded) {
    input.dataset.suggestLoaded = "1";
    scheduleSuggest(input, true);
  }
});

// Unbehandelte API-Fehler aus Seitenmodulen sichtbar machen statt sie still zu verschlucken.
window.addEventListener("unhandledrejection", (event) => {
  if (event.reason instanceof ApiError) {
    event.preventDefault();
    toastError(event.reason);
  }
});

// ---------------------------------------------------------------------------------------------
// Tastenkürzel
// ---------------------------------------------------------------------------------------------

const search = $("#global-search");
const go = (url) => () => (location.href = url);

if (search) registerShortcut("/", "Suche fokussieren", () => search.focus(), { group: "Allgemein" });
registerShortcut("g d", "Startseite", go("/"), { group: "Navigation" });
registerShortcut("g o", "Dokumente", go("/Documents"), { group: "Navigation" });
registerShortcut("g i", "Posteingang", go("/Inbox"), { group: "Navigation" });
registerShortcut("g a", "Assistent", go("/Assistant"), { group: "Navigation" });
registerShortcut("g r", "Steuern & Berichte", go("/Reports"), { group: "Navigation" });
registerShortcut("g p", "Verarbeitung", go("/Processing"), { group: "Navigation" });
if (isAdmin()) registerShortcut("g e", "Einstellungen", go("/Settings"), { group: "Navigation" });
if (isEditor() && uploadInput) registerShortcut("u", "Dateien hochladen", () => uploadInput.click(), { group: "Allgemein" });
registerShortcut("?", "Diese Hilfe anzeigen", showShortcutHelp, { group: "Allgemein" });

const KEY_LABELS = { Enter: "Eingabe", Escape: "Esc", ArrowUp: "↑", ArrowDown: "↓", ArrowLeft: "←", ArrowRight: "→" };

function keyLabel(key) {
  if (key.startsWith("Control+")) return `Strg+${keyLabel(key.slice(8))}`;
  return KEY_LABELS[key] ?? key;
}

function showShortcutHelp() {
  const groups = new Map();
  for (const shortcut of shortcuts()) {
    if (!groups.has(shortcut.group)) groups.set(shortcut.group, []);
    groups.get(shortcut.group).push(shortcut);
  }
  dialogs.custom({
    title: "Tastenkürzel",
    icon: "fa-keyboard",
    build(container) {
      container.className = "grid gap-4 sm:grid-cols-2";
      for (const [group, items] of groups) {
        const section = document.createElement("section");
        section.innerHTML = `<h3 class="muted mb-1.5 text-xs font-semibold uppercase">${escapeHtml(group)}</h3><dl class="space-y-1 text-sm"></dl>`;
        const list = section.querySelector("dl");
        for (const item of items) {
          const keys = item.keys
            .split(" ")
            .map((key) => `<kbd class="kbd">${escapeHtml(keyLabel(key))}</kbd>`)
            .join(' <span class="muted text-xs">dann</span> ');
          list.insertAdjacentHTML("beforeend", `<div class="flex items-center justify-between gap-3"><dt>${escapeHtml(item.description)}</dt><dd class="shrink-0">${keys}</dd></div>`);
        }
        container.append(section);
      }
    },
  });
}

let sequence = null;
let sequenceTimer = null;

document.addEventListener("keydown", (event) => {
  if (event.defaultPrevented || event.isComposing) return;
  if (document.querySelector("dialog[open]")) return;
  if (event.ctrlKey || event.metaKey) {
    // Kombinationen wie „Control+Enter“ gelten bewusst auch in Eingabefeldern (z. B. Speichern & weiter).
    if (event.altKey) return;
    const combo = `Control+${event.key.length === 1 ? event.key.toLowerCase() : event.key}`;
    const match = shortcuts().find((shortcut) => shortcut.keys === combo);
    if (match) {
      event.preventDefault();
      match.handler(event);
    }
    return;
  }
  if (event.altKey) return;
  if (isTypingTarget(event.target)) {
    if (event.key === "Escape" && event.target === search) search.blur();
    return;
  }
  const key = event.key;
  if (key.length !== 1 && key !== "Enter") return;
  // Eingabetaste auf Links/Schaltflächen behält ihr normales Verhalten.
  if (key === "Enter" && event.target.closest?.("a, button, summary, [role=button], [role=menuitem], [role=tab]")) return;
  const all = shortcuts();
  const combo = sequence ? `${sequence} ${key}` : key;
  const match = all.find((shortcut) => shortcut.keys === combo);
  clearTimeout(sequenceTimer);
  if (match) {
    sequence = null;
    event.preventDefault();
    match.handler(event);
    return;
  }
  if (!sequence && all.some((shortcut) => shortcut.keys.startsWith(`${key} `))) {
    sequence = key;
    sequenceTimer = setTimeout(() => (sequence = null), 1500);
    event.preventDefault();
    return;
  }
  sequence = null;
});
