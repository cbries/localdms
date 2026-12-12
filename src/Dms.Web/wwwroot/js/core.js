// Gemeinsame Hilfsfunktionen ohne Seiteneffekte beim Import.
// app.js und alle Seitenmodule importieren ausschließlich diese Datei (nie app.js), damit globale
// Ereignisbehandlungen nicht doppelt registriert werden: "./core.js" wird von allen Modulen unter
// derselben URL geladen und ist dadurch genau einmal pro Seite instanziiert.

export const $ = (selector, root = document) => root.querySelector(selector);
export const $$ = (selector, root = document) => Array.from(root.querySelectorAll(selector));

const LOCALE = "de-DE";
const numberFormat = new Intl.NumberFormat(LOCALE);
const dateFormat = new Intl.DateTimeFormat(LOCALE, { day: "2-digit", month: "2-digit", year: "numeric" });
const dateTimeFormat = new Intl.DateTimeFormat(LOCALE, { day: "2-digit", month: "2-digit", year: "numeric", hour: "2-digit", minute: "2-digit" });
const timeFormat = new Intl.DateTimeFormat(LOCALE, { hour: "2-digit", minute: "2-digit", second: "2-digit" });

export const isEditor = () => document.body?.dataset.editor === "true";
export const isAdmin = () => document.body?.dataset.admin === "true";

// ---------------------------------------------------------------------------------------------
// Formatierung
// ---------------------------------------------------------------------------------------------

export function escapeHtml(value) {
  return String(value ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;")
    .replaceAll("'", "&#39;");
}

export const formatNumber = (value) => (value == null || Number.isNaN(Number(value)) ? "–" : numberFormat.format(value));

export function formatBytes(bytes) {
  if (bytes == null || Number.isNaN(Number(bytes))) return "–";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let value = Number(bytes);
  let unit = 0;
  while (Math.abs(value) >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit++;
  }
  const digits = unit === 0 ? 0 : value < 10 ? 1 : 0;
  return `${value.toLocaleString(LOCALE, { maximumFractionDigits: digits, minimumFractionDigits: digits })} ${units[unit]}`;
}

export function formatMoney(amount, currency = "EUR") {
  if (amount == null || amount === "") return "–";
  try {
    return new Intl.NumberFormat(LOCALE, { style: "currency", currency: currency || "EUR" }).format(Number(amount));
  } catch {
    // Unbekannter Währungscode: nur Buchstaben und Währungszeichen übernehmen (das Ergebnis landet in HTML).
    const code = String(currency ?? "").replace(/[^\p{L}\p{Sc}]/gu, "").slice(0, 8);
    return `${Number(amount).toLocaleString(LOCALE, { minimumFractionDigits: 2, maximumFractionDigits: 2 })} ${code}`.trim();
  }
}

const toDate = (value) => (value instanceof Date ? value : value ? new Date(value) : null);

export function formatDate(value) {
  const date = toDate(value);
  return date && !Number.isNaN(date.getTime()) ? dateFormat.format(date) : "–";
}

export function formatDateTime(value) {
  const date = toDate(value);
  return date && !Number.isNaN(date.getTime()) ? dateTimeFormat.format(date) : "–";
}

export function formatTime(value) {
  const date = toDate(value);
  return date && !Number.isNaN(date.getTime()) ? timeFormat.format(date) : "";
}

/** Dauer in Millisekunden als kurzer Text ("850 ms", "12 s", "3 Min. 20 s", "1 Std. 5 Min."). */
export function formatDuration(ms) {
  if (ms == null || Number.isNaN(Number(ms))) return "–";
  if (ms < 1000) return `${Math.round(ms)} ms`;
  const seconds = Math.round(ms / 1000);
  if (seconds < 60) return `${seconds} s`;
  const minutes = Math.floor(seconds / 60);
  if (minutes < 60) return seconds % 60 ? `${minutes} Min. ${seconds % 60} s` : `${minutes} Min.`;
  const hours = Math.floor(minutes / 60);
  if (hours < 48) return minutes % 60 ? `${hours} Std. ${minutes % 60} Min.` : `${hours} Std.`;
  return `${Math.round(hours / 24)} Tage`;
}

export function formatRelative(value) {
  const date = toDate(value);
  if (!date || Number.isNaN(date.getTime())) return "–";
  const diff = Math.round((Date.now() - date.getTime()) / 1000);
  if (diff < 0) return formatDateTime(date);
  if (diff < 45) return "gerade eben";
  if (diff < 3600) return `vor ${Math.max(1, Math.round(diff / 60))} Min.`;
  if (diff < 86400) return `vor ${Math.round(diff / 3600)} Std.`;
  if (diff < 7 * 86400) return `vor ${Math.round(diff / 86400)} Tag${Math.round(diff / 86400) === 1 ? "" : "en"}`;
  return formatDateTime(date);
}

/** Deutsche Dezimalschreibweise ("1.234,50") für Eingabefelder. */
export function formatDecimalInput(value) {
  if (value == null || value === "") return "";
  const number = Number(value);
  return Number.isNaN(number) ? String(value) : number.toLocaleString(LOCALE, { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

// ---------------------------------------------------------------------------------------------
// Allgemeine Helfer
// ---------------------------------------------------------------------------------------------

export function debounce(fn, wait = 250) {
  let timer;
  const wrapped = (...args) => {
    clearTimeout(timer);
    timer = setTimeout(() => fn(...args), wait);
  };
  wrapped.cancel = () => clearTimeout(timer);
  return wrapped;
}

export const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

export function isTypingTarget(target) {
  if (!(target instanceof Element)) return false;
  if (target.isContentEditable) return true;
  const tag = target.tagName;
  if (tag === "TEXTAREA" || tag === "SELECT") return true;
  if (tag !== "INPUT") return false;
  return !["checkbox", "radio", "button", "submit", "reset", "range", "color", "file"].includes(target.type);
}

/** Kopiert Text in die Zwischenablage – mit Rückfall für unverschlüsselte LAN-Zugriffe (http://), wo navigator.clipboard fehlt. */
export async function copyText(text) {
  if (navigator.clipboard && window.isSecureContext) {
    try {
      await navigator.clipboard.writeText(text);
      return true;
    } catch {
      // Rückfall unten
    }
  }
  const area = document.createElement("textarea");
  area.value = text;
  area.setAttribute("readonly", "");
  area.style.position = "fixed";
  area.style.opacity = "0";
  area.style.left = "-9999px";
  document.body.append(area);
  area.select();
  let ok = false;
  try {
    ok = document.execCommand("copy");
  } catch {
    ok = false;
  }
  area.remove();
  return ok;
}

export function readJsonScript(id, fallback = null) {
  const element = document.getElementById(id);
  if (!element) return fallback;
  try {
    return JSON.parse(element.textContent || "null") ?? fallback;
  } catch {
    return fallback;
  }
}

// ---------------------------------------------------------------------------------------------
// API-Zugriff
// ---------------------------------------------------------------------------------------------

export const csrfToken = () => document.querySelector('meta[name="request-verification-token"]')?.getAttribute("content") ?? "";

export class ApiError extends Error {
  constructor(message, status, body) {
    super(message);
    this.name = "ApiError";
    this.status = status;
    this.body = body;
  }
}

async function toApiError(response) {
  let message = "";
  let body = null;
  try {
    const type = response.headers.get("content-type") ?? "";
    if (type.includes("json")) {
      body = await response.json();
      message = body?.detail || body?.title || body?.error || "";
      if (!message && body?.errors) message = Object.values(body.errors).flat().join(" ");
    } else {
      const text = (await response.text()).trim();
      if (text && text.length < 400 && !text.startsWith("<")) message = text;
    }
  } catch {
    // Antwort ohne verwertbaren Inhalt
  }
  switch (response.status) {
    case 401:
      message = "Ihre Sitzung ist abgelaufen. Bitte melden Sie sich erneut an.";
      break;
    case 403:
      message ||= "Für diese Aktion fehlt die Berechtigung.";
      break;
    case 404:
      message ||= "Der Eintrag wurde nicht gefunden – evtl. wurde er zwischenzeitlich gelöscht.";
      break;
    case 413:
      message ||= "Die Anfrage ist zu groß.";
      break;
    case 429:
      message ||= "Zu viele Anfragen – bitte kurz warten.";
      break;
    default:
      if (response.status >= 500) message ||= `Serverfehler (${response.status}). Details stehen im Protokoll unter „Verarbeitung“.`;
      message ||= `Anfrage fehlgeschlagen (${response.status}).`;
  }
  return new ApiError(message, response.status, body);
}

/**
 * Ruft die eigene API auf. JSON-Bodies werden serialisiert, das Antiforgery-Token automatisch gesetzt.
 * Gibt geparstes JSON (bzw. Text) zurück und wirft bei HTTP-Fehlern einen ApiError mit deutscher Meldung.
 */
export async function api(url, { method = "GET", body, headers = {}, signal, raw = false } = {}) {
  const init = { method, headers: { Accept: "application/json", ...headers }, signal, credentials: "same-origin" };
  if (method !== "GET" && method !== "HEAD") init.headers.RequestVerificationToken = csrfToken();
  if (body instanceof FormData || body instanceof Blob || typeof body === "string") init.body = body;
  else if (body !== undefined) {
    init.headers["Content-Type"] = "application/json";
    init.body = JSON.stringify(body);
  }
  let response;
  try {
    response = await fetch(url, init);
  } catch (error) {
    if (error?.name === "AbortError") throw error;
    throw new ApiError("Der Server ist nicht erreichbar. Läuft der Web-Container?", 0, null);
  }
  if (!response.ok) throw await toApiError(response);
  if (raw) return response;
  if (response.status === 204) return null;
  const type = response.headers.get("content-type") ?? "";
  return type.includes("json") ? response.json() : response.text();
}

export const apiPost = (url, body, options = {}) => api(url, { ...options, method: "POST", body });

// ---------------------------------------------------------------------------------------------
// Toasts
// ---------------------------------------------------------------------------------------------

const TOAST_ICONS = {
  info: "fa-circle-info text-sky-500",
  success: "fa-circle-check text-emerald-500",
  warning: "fa-triangle-exclamation text-amber-500",
  error: "fa-circle-exclamation text-rose-500",
};

/**
 * Zeigt eine kurze Meldung oben rechts. Fehler bleiben länger stehen; optional mit Aktionsschaltfläche.
 * @param {string} message
 * @param {"info"|"success"|"warning"|"error"} type
 * @param {{timeout?: number, action?: {label: string, onClick?: Function, href?: string}}} options
 */
export function toast(message, type = "info", { timeout, action } = {}) {
  const host = document.getElementById("toasts");
  if (!host) return null;
  const element = document.createElement("div");
  element.className = "toast";
  element.setAttribute("role", type === "error" ? "alert" : "status");
  element.innerHTML = `<i class="fa-solid ${TOAST_ICONS[type] ?? TOAST_ICONS.info} mt-0.5"></i>
    <div class="min-w-0 flex-1"><div class="break-words" data-toast-text></div><div data-toast-action></div></div>
    <button type="button" class="muted -mt-0.5 -mr-1 cursor-pointer px-1 hover:text-slate-900 dark:hover:text-white" aria-label="Meldung schließen"><i class="fa-solid fa-xmark"></i></button>`;
  element.querySelector("[data-toast-text]").textContent = message;
  if (action) {
    const target = element.querySelector("[data-toast-action]");
    const link = document.createElement(action.href ? "a" : "button");
    link.className = "mt-1 inline-block cursor-pointer text-sm font-semibold text-brand-700 hover:underline dark:text-brand-300";
    link.textContent = action.label;
    if (action.href) link.href = action.href;
    else link.type = "button";
    link.addEventListener("click", (event) => {
      action.onClick?.(event);
      close();
    });
    target.append(link);
  }
  const close = () => {
    element.style.transition = "opacity .2s, transform .2s";
    element.style.opacity = "0";
    element.style.transform = "translateX(1rem)";
    setTimeout(() => element.remove(), 200);
  };
  element.querySelector("button[aria-label]").addEventListener("click", close);
  host.append(element);
  while (host.children.length > 5) host.firstElementChild.remove();
  const duration = timeout ?? (type === "error" ? 10000 : action ? 8000 : 4500);
  if (duration > 0) {
    let timer = setTimeout(close, duration);
    element.addEventListener("mouseenter", () => clearTimeout(timer));
    element.addEventListener("mouseleave", () => (timer = setTimeout(close, 2500)));
  }
  return { close };
}

/** Merkt eine Meldung für die nächste Seite vor (z. B. vor location.reload()). app.js zeigt sie nach dem Laden an. */
export function flashAfterReload(message, type = "success") {
  try {
    sessionStorage.setItem("dms-flash", JSON.stringify({ message, type, at: Date.now() }));
  } catch {
    // ohne sessionStorage entfällt die Meldung
  }
}

export function takeFlash() {
  try {
    const raw = sessionStorage.getItem("dms-flash");
    if (!raw) return null;
    sessionStorage.removeItem("dms-flash");
    const flash = JSON.parse(raw);
    return Date.now() - (flash.at ?? 0) < 30000 ? flash : null;
  } catch {
    return null;
  }
}

/** Meldet einen Fehler einheitlich (ApiError oder beliebiger Fehler). */
export function toastError(error, prefix = "") {
  if (error?.name === "AbortError") return;
  const message = error?.message || "Unbekannter Fehler.";
  const options = error?.status === 401 ? { action: { label: "Neu anmelden", href: `/Account/Login?returnUrl=${encodeURIComponent(location.pathname + location.search)}` } } : {};
  toast(prefix ? `${prefix}: ${message}` : message, "error", options);
}

// ---------------------------------------------------------------------------------------------
// Dialoge (eigene <dialog>-Elemente statt confirm()/prompt(): Dunkelmodus, Fokusführung, deutsche Texte)
// ---------------------------------------------------------------------------------------------

function createDialog({ title, message, icon, danger, confirmLabel, cancelLabel, wide = false }) {
  const dialog = document.createElement("dialog");
  dialog.className = `m-auto ${wide ? "w-[40rem]" : "w-[28rem]"} max-w-[calc(100vw-2rem)] rounded-xl bg-white p-0 text-slate-900 shadow-2xl ring-1 ring-slate-200 backdrop:bg-slate-900/50 backdrop:backdrop-blur-[2px] dark:bg-slate-900 dark:text-slate-100 dark:ring-slate-700`;
  const tone = danger
    ? "bg-rose-100 text-rose-600 dark:bg-rose-900/40 dark:text-rose-300"
    : "bg-brand-100 text-brand-700 dark:bg-brand-900/40 dark:text-brand-200";
  dialog.innerHTML = `<form method="dialog" class="space-y-4 p-5" novalidate>
      <div class="flex items-start gap-3">
        <span class="flex size-10 shrink-0 items-center justify-center rounded-full ${tone}"><i class="fa-solid ${icon}"></i></span>
        <div class="min-w-0 flex-1 pt-1">
          <h2 class="text-base font-semibold" data-dialog-title></h2>
          <div class="muted mt-1 text-sm break-words whitespace-pre-line" data-dialog-message></div>
        </div>
      </div>
      <div data-dialog-extra></div>
      <div class="flex flex-wrap justify-end gap-2 pt-1">
        <button type="button" class="btn btn-secondary" data-dialog-cancel></button>
        <button type="submit" class="btn ${danger ? "btn-danger" : "btn-primary"}" value="ok" data-dialog-ok></button>
      </div>
    </form>`;
  dialog.querySelector("[data-dialog-title]").textContent = title;
  const messageElement = dialog.querySelector("[data-dialog-message]");
  if (message) messageElement.textContent = message;
  else messageElement.remove();
  dialog.querySelector("[data-dialog-ok]").textContent = confirmLabel;
  const cancel = dialog.querySelector("[data-dialog-cancel]");
  if (cancelLabel) cancel.textContent = cancelLabel;
  else cancel.remove();
  cancel.addEventListener("click", () => dialog.close("cancel"));
  // Klick auf den abgedunkelten Hintergrund schließt wie "Abbrechen".
  dialog.addEventListener("click", (event) => {
    if (event.target !== dialog) return;
    const rect = dialog.getBoundingClientRect();
    const inside = event.clientX >= rect.left && event.clientX <= rect.right && event.clientY >= rect.top && event.clientY <= rect.bottom;
    if (!inside) dialog.close("cancel");
  });
  document.body.append(dialog);
  return dialog;
}

function runDialog(dialog, focus, resolveValue) {
  return new Promise((resolve) => {
    const previous = document.activeElement;
    dialog.addEventListener(
      "close",
      () => {
        const value = resolveValue(dialog.returnValue === "ok");
        dialog.remove();
        if (previous instanceof HTMLElement && previous.isConnected) previous.focus({ preventScroll: true });
        resolve(value);
      },
      { once: true },
    );
    dialog.showModal();
    focus?.focus();
  });
}

export const dialogs = {
  /** Bestätigung; liefert true/false. */
  confirm({ title = "Bitte bestätigen", message = "", confirmLabel = "OK", cancelLabel = "Abbrechen", danger = false, icon } = {}) {
    const dialog = createDialog({ title, message, danger, confirmLabel, cancelLabel, icon: icon ?? (danger ? "fa-triangle-exclamation" : "fa-circle-question") });
    // Bei gefährlichen Aktionen liegt der Fokus auf "Abbrechen", damit Enter nichts Unwiderrufliches auslöst.
    const focus = danger ? dialog.querySelector("[data-dialog-cancel]") : dialog.querySelector("[data-dialog-ok]");
    return runDialog(dialog, focus, (ok) => ok);
  },

  /** Hinweis mit nur einer Schaltfläche. */
  alert({ title = "Hinweis", message = "", confirmLabel = "OK", icon = "fa-circle-info" } = {}) {
    const dialog = createDialog({ title, message, confirmLabel, cancelLabel: null, icon });
    return runDialog(dialog, dialog.querySelector("[data-dialog-ok]"), () => undefined);
  },

  /**
   * Texteingabe; liefert den Text oder null bei Abbruch. Mit `checkbox: {label, checked}` wird stattdessen
   * `{value, checked}` geliefert. `inputAttributes` erlaubt z. B. Vorschlagslisten (data-tag-suggest).
   */
  prompt({ title = "Eingabe", message = "", label = "", value = "", placeholder = "", confirmLabel = "OK", maxLength = 200, required = true, icon = "fa-pen", checkbox = null, inputAttributes = {} } = {}) {
    const dialog = createDialog({ title, message, confirmLabel, cancelLabel: "Abbrechen", icon });
    const extra = dialog.querySelector("[data-dialog-extra]");
    const id = `dlg-input-${Math.random().toString(36).slice(2, 8)}`;
    extra.innerHTML = `${label ? `<label class="label" for="${id}"></label>` : ""}<input id="${id}" class="input" autocomplete="off" />${
      checkbox ? `<label class="mt-3 flex items-center gap-2 text-sm"><input type="checkbox" class="checkbox" data-dialog-check /><span></span></label>` : ""
    }`;
    if (label) extra.querySelector("label").textContent = label;
    const input = extra.querySelector("input");
    for (const [name, attributeValue] of Object.entries(inputAttributes)) input.setAttribute(name, attributeValue);
    input.value = value;
    input.placeholder = placeholder;
    if (maxLength) input.maxLength = maxLength;
    const check = extra.querySelector("[data-dialog-check]");
    if (check) {
      check.checked = !!checkbox.checked;
      check.nextElementSibling.textContent = checkbox.label;
    }
    const ok = dialog.querySelector("[data-dialog-ok]");
    const update = () => (ok.disabled = required && !input.value.trim());
    input.addEventListener("input", update);
    update();
    dialog.querySelector("form").addEventListener("submit", (event) => {
      if (required && !input.value.trim()) event.preventDefault();
    });
    const result = runDialog(dialog, input, (confirmed) => {
      if (!confirmed) return null;
      return check ? { value: input.value.trim(), checked: check.checked } : input.value.trim();
    });
    input.select();
    return result;
  },

  /** Freier Inhalt (z. B. Tastenkürzel-Hilfe); `build` erhält den Inhaltsbereich. */
  custom({ title, icon = "fa-circle-info", confirmLabel = "Schließen", wide = true, build }) {
    const dialog = createDialog({ title, message: "", confirmLabel, cancelLabel: null, icon, wide });
    build?.(dialog.querySelector("[data-dialog-extra]"));
    return runDialog(dialog, dialog.querySelector("[data-dialog-ok]"), () => undefined);
  },
};

// ---------------------------------------------------------------------------------------------
// Tastenkürzel (zentrales Verzeichnis; app.js wertet aus, Seitenmodule registrieren zusätzliche Kürzel)
// ---------------------------------------------------------------------------------------------

const shortcutRegistry = [];

/**
 * Registriert ein Tastenkürzel. `keys` ist z. B. "j", "g d" (Sequenz) oder "?".
 * Kürzel greifen nicht, solange ein Eingabefeld fokussiert oder ein Dialog geöffnet ist.
 */
export function registerShortcut(keys, description, handler, { group = "Diese Seite" } = {}) {
  shortcutRegistry.push({ keys, description, handler, group });
}

export const shortcuts = () => shortcutRegistry.slice();

// ---------------------------------------------------------------------------------------------
// Vorschlagslisten (datalist) für Tags und Absender
// ---------------------------------------------------------------------------------------------

const suggestCache = new Map();

async function fetchSuggestions(kind, query) {
  const key = `${kind}:${query.toLowerCase()}`;
  if (suggestCache.has(key)) return suggestCache.get(key);
  const url = kind === "tags" ? `/api/catalog/tags?q=${encodeURIComponent(query)}` : `/api/catalog/correspondents?q=${encodeURIComponent(query)}`;
  const promise = api(url)
    .then((items) => (Array.isArray(items) ? items.map((i) => i.name).filter(Boolean) : []))
    .catch(() => []);
  suggestCache.set(key, promise);
  if (suggestCache.size > 200) suggestCache.delete(suggestCache.keys().next().value);
  return promise;
}

function datalistFor(input) {
  let id = input.getAttribute("list");
  let list = id ? document.getElementById(id) : null;
  if (!list) {
    id ||= `dl-${Math.random().toString(36).slice(2, 9)}`;
    list = document.createElement("datalist");
    list.id = id;
    document.body.append(list);
    input.setAttribute("list", id);
  }
  return list;
}

/**
 * Füllt die datalist eines Eingabefelds passend zur Eingabe. Bei Tag-Feldern (kommagetrennt) wird nur der
 * letzte Eintrag gesucht und die Vorschläge enthalten die bereits getippten Tags, damit die Auswahl den Wert ergänzt.
 */
export async function updateSuggestions(input) {
  const multi = input.hasAttribute("data-tag-suggest");
  const kind = multi ? "tags" : "correspondents";
  const raw = input.value;
  const parts = multi ? raw.split(",") : [raw];
  const query = parts[parts.length - 1].trim();
  const prefix = multi ? parts.slice(0, -1).map((p) => p.trim()).filter(Boolean) : [];
  const names = await fetchSuggestions(kind, query);
  if (input.value !== raw) return; // inzwischen weitergetippt
  const list = datalistFor(input);
  const existing = new Set(prefix.map((p) => p.toLowerCase()));
  const options = names
    .filter((name) => !existing.has(name.toLowerCase()))
    .slice(0, 30)
    .map((name) => (multi && prefix.length ? `${prefix.join(", ")}, ${name}` : name));
  list.replaceChildren(
    ...options.map((value) => {
      const option = document.createElement("option");
      option.value = value;
      return option;
    }),
  );
}

// ---------------------------------------------------------------------------------------------
// Sonstiges
// ---------------------------------------------------------------------------------------------

/** Ersetzt den Inhalt eines Buttons durch Spinner + Text und liefert eine Funktion zum Zurücksetzen. */
export function setBusy(button, label) {
  if (!button || button.dataset.busy === "1") return () => {};
  const original = button.innerHTML;
  const wasDisabled = button.disabled;
  button.dataset.busy = "1";
  button.innerHTML = `<i class="fa-solid fa-circle-notch fa-spin"></i><span></span>`;
  button.querySelector("span").textContent = label ?? button.dataset.busyLabel ?? "Bitte warten …";
  if ("disabled" in button) button.disabled = true;
  button.setAttribute("aria-busy", "true");
  return () => {
    if (!button.isConnected) return;
    button.innerHTML = original;
    if ("disabled" in button) button.disabled = wasDisabled;
    button.removeAttribute("aria-busy");
    delete button.dataset.busy;
  };
}

/** Wiederholt eine Funktion in festen Abständen; pausiert, solange der Tab im Hintergrund ist. */
export function poll(fn, interval, { immediate = true } = {}) {
  let timer = null;
  let stopped = false;
  let running = false;
  const tick = async () => {
    if (stopped) return;
    if (document.hidden) {
      timer = setTimeout(tick, interval);
      return;
    }
    if (!running) {
      running = true;
      try {
        await fn();
      } catch {
        // Fehler werden im nächsten Durchlauf erneut versucht.
      } finally {
        running = false;
      }
    }
    if (!stopped) timer = setTimeout(tick, interval);
  };
  const onVisible = () => {
    if (!document.hidden && !stopped) {
      clearTimeout(timer);
      tick();
    }
  };
  document.addEventListener("visibilitychange", onVisible);
  if (immediate) tick();
  else timer = setTimeout(tick, interval);
  return () => {
    stopped = true;
    clearTimeout(timer);
    document.removeEventListener("visibilitychange", onVisible);
  };
}
