// Dokumentdetails: Ansicht (PDF/Text), Reiter, Metadaten bearbeiten, Prüfen & weiter, Neuverarbeitung,
// Papierkorb, Textseiten, Fundstellen und automatische Aktualisierung während der Verarbeitung.
import {
  $,
  $$,
  api,
  copyText,
  dialogs,
  escapeHtml,
  flashAfterReload,
  formatDecimalInput,
  formatNumber,
  poll,
  registerShortcut,
  setBusy,
  toast,
  toastError,
} from "./core.js";
import { createPdfViewer, highlightTerms } from "./pdfviewer.js";

const root = $("[data-details]");
if (root) init(root);

export function hasFragmentedOcrLines(page) {
  if (page.source !== "Ocr" || !page.text) return false;
  const lines = page.text.split(/\r?\n/).map((line) => line.trim()).filter(Boolean);
  return lines.length >= 8 && lines.filter((line) => line.length <= 3).length >= lines.length / 2;
}

function init(root) {
  const id = root.dataset.id;
  const viewerKind = root.dataset.viewer;
  const query = root.dataset.query ?? "";
  const inboxFilter = root.dataset.inbox ?? "";
  const editable = root.dataset.editable === "true";
  const form = $("form[data-meta-form]", root);
  let pdf = null;

  // ----------------------------------------------------------------------------------------------
  // URL-Helfer: Seite, Suchbegriff und Posteingangsmodus bleiben bei Neuladen erhalten
  // ----------------------------------------------------------------------------------------------

  let currentPage = Number(root.dataset.page) || 1;

  function urlWith(changes = {}) {
    const url = new URL(location.href);
    for (const [key, value] of Object.entries(changes)) {
      if (value == null || value === "") url.searchParams.delete(key);
      else url.searchParams.set(key, value);
    }
    return url.pathname + url.search + url.hash;
  }

  const detailUrl = (documentId) => `/Documents/${documentId}${inboxFilter ? `?inbox=${encodeURIComponent(inboxFilter)}` : ""}`;
  const inboxUrl = () => `/Inbox${inboxFilter && inboxFilter !== "all" ? `?filter=${encodeURIComponent(inboxFilter)}` : ""}`;

  function reload(message, type = "success") {
    if (message) flashAfterReload(message, type);
    guardActive = false;
    const target = new URL(urlWith({ page: currentPage > 1 ? currentPage : null }), location.origin);
    // Gleiche Adresse mit #Reiter würde nur springen statt neu zu laden.
    if (target.pathname + target.search === location.pathname + location.search) location.reload();
    else location.replace(target.pathname + target.search + target.hash);
  }

  // ----------------------------------------------------------------------------------------------
  // Reiter
  // ----------------------------------------------------------------------------------------------

  const tabs = $$("[data-tab]", root);
  const panels = $$("[data-panel]", root);
  const tabLoaders = { text: () => loadTextPanel() };

  function showTab(name, { focus = false } = {}) {
    if (!panels.some((panel) => panel.dataset.panel === name)) name = "meta";
    for (const tab of tabs) {
      const active = tab.dataset.tab === name;
      tab.classList.toggle("active", active);
      tab.setAttribute("aria-selected", String(active));
      tab.tabIndex = active ? 0 : -1;
      if (active && focus) tab.focus();
    }
    for (const panel of panels) panel.classList.toggle("hidden", panel.dataset.panel !== name);
    tabLoaders[name]?.();
    history.replaceState(history.state, "", urlWith({}).split("#")[0] + (name === "meta" ? "" : `#${name}`));
  }

  for (const tab of tabs) {
    tab.addEventListener("click", () => showTab(tab.dataset.tab));
    tab.addEventListener("keydown", (event) => {
      if (event.key !== "ArrowRight" && event.key !== "ArrowLeft") return;
      event.preventDefault();
      const index = tabs.indexOf(tab) + (event.key === "ArrowRight" ? 1 : -1);
      showTab(tabs[(index + tabs.length) % tabs.length].dataset.tab, { focus: true });
    });
  }
  // ----------------------------------------------------------------------------------------------
  // Text (für Textansicht und Reiter „Text“ – nur einmal laden)
  // ----------------------------------------------------------------------------------------------

  let textPromise = null;
  const loadText = () => (textPromise ??= api(`/api/documents/${id}/text`));

  const SOURCES = { None: "kein Text", Embedded: "Textebene", Ocr: "OCR", Office: "Office", Converted: "Konvertiert", Plain: "Textdatei", Email: "E-Mail", Vision: "Bildanalyse" };
  const QUALITY = { Empty: ["leer", "badge-gray"], Poor: ["schwach", "badge-red"], Fair: ["mittel", "badge-yellow"], Good: ["gut", "badge-green"] };

  function highlight(text, terms) {
    if (!terms.length) return escapeHtml(text);
    const pattern = new RegExp(`(${terms.map((term) => term.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")).join("|")})`, "giu");
    return text
      .split(pattern)
      .map((part, index) => (index % 2 === 1 ? `<mark class="rounded bg-yellow-200 px-0.5 dark:bg-yellow-600/50 dark:text-white">${escapeHtml(part)}</mark>` : escapeHtml(part)))
      .join("");
  }

  function renderPages(container, pages, { compact = false, terms = [] } = {}) {
    container.innerHTML = "";
    if (!pages.length) {
      container.innerHTML = `<div class="alert alert-info"><i class="fa-solid fa-circle-info mt-0.5"></i><div>Für dieses Dokument ist (noch) kein Text vorhanden. Bei gescannten Dokumenten entsteht er durch die Texterkennung (OCR).</div></div>`;
      return;
    }
    for (const page of pages) {
      const section = document.createElement("section");
      section.dataset.textPage = page.page;
      section.className = compact ? "rounded-lg border border-slate-200 dark:border-slate-700" : "mx-auto max-w-3xl rounded-lg bg-white shadow-sm dark:bg-slate-900";
      const [qualityLabel, qualityClass] = QUALITY[page.quality] ?? [page.quality, "badge-gray"];
      const confidence = page.confidence == null ? "" : ` · OCR-Konfidenz: ${formatNumber(page.confidence)} / 100`;
      const indexStatus = page.indexed
        ? page.source === "Ocr" && page.confidence == null ? '<span class="badge badge-yellow">Confidence unbekannt</span>' : ""
        : '<span class="badge badge-red">nicht indexiert · OCR schwach</span>';
      const fragmented = compact && hasFragmentedOcrLines(page);
      const canCompact = compact && page.source === "Ocr" && !!page.text?.trim();
      section.innerHTML = `
        <header class="flex flex-wrap items-center gap-2 border-b border-slate-100 px-3 py-1.5 text-xs dark:border-slate-800">
          <span class="font-semibold">Seite ${formatNumber(page.page)}</span>
          <span class="muted">${escapeHtml(SOURCES[page.source] ?? page.source)}${confidence}</span>
          <span class="badge ${qualityClass}">${escapeHtml(qualityLabel)}</span>
          ${indexStatus}
          <button type="button" data-copy-page class="btn-icon ml-auto size-7 text-xs" title="Text dieser Seite kopieren" aria-label="Text von Seite ${page.page} kopieren"><i class="fa-regular fa-copy"></i></button>
        </header>
        ${canCompact ? `<div class="px-3 pt-2 text-xs"><button type="button" data-toggle-lines class="text-brand-600 hover:underline" aria-pressed="${fragmented}">${fragmented ? "Zeilenumbrüche anzeigen" : "Kompakt anzeigen"}</button>${fragmented ? '<span class="muted ml-2">Viele kurze OCR-Zeilen erkannt.</span>' : ""}</div>` : ""}
        <pre class="max-w-none p-3 font-sans text-sm leading-relaxed break-words ${fragmented ? "whitespace-normal" : "whitespace-pre-wrap"}">${page.text?.trim() ? highlight(page.text, terms) : '<span class="muted">(kein Text auf dieser Seite)</span>'}</pre>`;
      section.querySelector("[data-copy-page]").addEventListener("click", async () => {
        const ok = await copyText(page.text ?? "");
        toast(ok ? `Text von Seite ${page.page} kopiert.` : "Kopieren nicht möglich.", ok ? "success" : "warning", { timeout: 2000 });
      });
      section.querySelector("[data-toggle-lines]")?.addEventListener("click", (event) => {
        const button = event.currentTarget;
        const isCompact = button.getAttribute("aria-pressed") !== "true";
        button.setAttribute("aria-pressed", String(isCompact));
        button.textContent = isCompact ? "Zeilenumbrüche anzeigen" : "Kompakt anzeigen";
        section.querySelector("pre").classList.toggle("whitespace-normal", isCompact);
        section.querySelector("pre").classList.toggle("whitespace-pre-wrap", !isCompact);
      });
      container.append(section);
    }
  }

  let textPanelLoaded = false;
  async function loadTextPanel() {
    if (textPanelLoaded) return;
    textPanelLoaded = true;
    const container = $("[data-text-pages]", root);
    if (!container) return;
    try {
      renderPages(container, await loadText(), { compact: true, terms: highlightTerms(query) });
    } catch (error) {
      textPanelLoaded = false;
      textPromise = null;
      container.innerHTML = `<div class="alert alert-error"><i class="fa-solid fa-triangle-exclamation mt-0.5"></i><div>Text konnte nicht geladen werden: ${escapeHtml(error.message)}</div></div>`;
    }
  }

  // ----------------------------------------------------------------------------------------------
  // Dokumentansicht
  // ----------------------------------------------------------------------------------------------

  const viewerSection = $("[data-viewer-section]", root);
  const textViewer = $("[data-text-viewer]", root);

  if (viewerKind === "pdf" && viewerSection) {
    pdf = createPdfViewer(viewerSection, {
      url: `/api/documents/${id}/file/view`,
      page: currentPage,
      query,
      onPageChange(page) {
        currentPage = page;
      },
    });
    pdf.ready.catch((error) => console.warn("PDF-Ansicht:", error));
  } else if (textViewer) {
    loadText()
      .then((pages) => {
        renderPages(textViewer, pages, { terms: highlightTerms(query) });
        textViewer.classList.add("space-y-4");
        if (currentPage > 1) $(`[data-text-page="${currentPage}"]`, textViewer)?.scrollIntoView({ block: "start" });
        else $("mark", textViewer)?.scrollIntoView({ block: "center" });
      })
      .catch((error) => {
        textViewer.innerHTML = `<div class="alert alert-error"><i class="fa-solid fa-triangle-exclamation mt-0.5"></i><div>Text konnte nicht geladen werden: ${escapeHtml(error.message)}</div></div>`;
      });
  }

  // Fundstellen der erkannten Angaben anzeigen
  root.addEventListener("click", (event) => {
    const button = event.target.closest?.("[data-goto-page]");
    if (!button) return;
    const page = Number(button.dataset.gotoPage);
    const find = button.dataset.find ?? "";
    if (window.matchMedia("(max-width: 1023px)").matches) viewerSection?.scrollIntoView({ behavior: "smooth", block: "start" });
    if (pdf) {
      pdf.goToPage(page);
      if (find) {
        const input = $('[data-pdf="find"]', viewerSection);
        if (input) input.value = find;
        pdf.find(find, { phrase: true });
      }
      return;
    }
    const target = textViewer ? $(`[data-text-page="${page}"]`, textViewer) : null;
    if (target) {
      if (find) {
        const pre = $("pre", target);
        loadText().then((pages) => {
          const text = pages.find((p) => p.page === page)?.text ?? "";
          pre.innerHTML = highlight(text, [find]);
          $("mark", pre)?.scrollIntoView({ behavior: "smooth", block: "center" });
        });
      } else target.scrollIntoView({ behavior: "smooth", block: "start" });
    } else {
      showTab("text");
    }
  });

  // ----------------------------------------------------------------------------------------------
  // Metadaten bearbeiten
  // ----------------------------------------------------------------------------------------------

  const fields = () => (form ? $$("[data-field]", form) : []);
  const dirtyHint = $("[data-dirty-hint]", root);
  const rememberRule = $("[data-remember-rule]", root);
  let guardActive = true;

  const parseAmount = (value) => {
    const cleaned = String(value ?? "").replace(/[€\s]|EUR/gi, "");
    if (!cleaned) return null;
    const normalized = cleaned.includes(",") || /^-?\d{1,3}(\.\d{3})+$/.test(cleaned) ? cleaned.replace(/\./g, "").replace(",", ".") : cleaned;
    const number = Number(normalized);
    return Number.isFinite(number) ? number : NaN;
  };

  function normalizedValue(field) {
    const value = field.value.trim();
    if (field.dataset.kind === "amount") {
      const amount = parseAmount(value);
      return amount == null ? "" : Number.isNaN(amount) ? value : amount.toFixed(2);
    }
    if (field.dataset.field === "tags") return value.split(",").map((tag) => tag.trim()).filter(Boolean).join(", ");
    if (field.dataset.field === "currency") return value.toUpperCase();
    return value;
  }

  function normalizedOriginal(field) {
    const clone = { value: field.dataset.original ?? "", dataset: field.dataset };
    return normalizedValue(clone);
  }

  const changedFields = () => fields().filter((field) => normalizedValue(field) !== normalizedOriginal(field));
  const isDirty = () => editable && changedFields().length > 0;

  function updateDirty() {
    const dirty = isDirty();
    if (dirtyHint) dirtyHint.hidden = !dirty;
    for (const field of fields()) {
      const changed = normalizedValue(field) !== normalizedOriginal(field);
      field.classList.toggle("ring-2", changed);
      field.classList.toggle("ring-amber-300", changed);
    }
  }

  if (form && editable) {
    form.addEventListener("input", updateDirty);
    form.addEventListener("change", updateDirty);
    form.addEventListener("focusout", (event) => {
      const field = event.target;
      if (field?.dataset?.kind !== "amount") return;
      const amount = parseAmount(field.value);
      if (amount != null && !Number.isNaN(amount)) field.value = formatDecimalInput(amount);
      updateDirty();
    });
    form.addEventListener("submit", (event) => {
      event.preventDefault();
      save();
    });
    window.addEventListener("beforeunload", (event) => {
      if (guardActive && isDirty()) {
        event.preventDefault();
        event.returnValue = "";
      }
    });
  }

  /** Speichert geänderte Felder. Liefert true bei Erfolg (oder wenn nichts zu speichern war). */
  async function save({ quiet = false } = {}) {
    if (!form || !editable) return true;
    const changed = changedFields();
    if (!changed.length) {
      if (!quiet) toast("Keine Änderungen zu speichern.", "info", { timeout: 2000 });
      return true;
    }
    for (const field of changed) {
      if (field.dataset.kind === "amount" && Number.isNaN(parseAmount(field.value))) {
        toast(`Bitte einen gültigen Betrag eingeben (z. B. 1.234,56).`, "warning");
        field.focus();
        return false;
      }
    }
    const title = $('[data-field="title"]', form);
    if (title && changed.includes(title) && !title.value.trim()) {
      toast("Der Titel darf nicht leer sein.", "warning");
      title.focus();
      return false;
    }
    const values = {};
    for (const field of changed) values[field.dataset.field] = field.dataset.kind === "amount" ? (parseAmount(field.value)?.toFixed(2) ?? "") : field.value.trim();

    const saveButton = $("[data-save]", root);
    const restore = saveButton ? setBusy(saveButton, "Speichert …") : () => {};
    try {
      const result = await api(`/api/documents/${id}`, { method: "POST", body: { values, rememberRule: !!rememberRule?.checked } });
      if (result && result.success === false) throw new Error(result.error ?? "Speichern fehlgeschlagen.");
      const needsReload = changed.some((field) => ["document_type", "category"].includes(field.dataset.field) || field.dataset.added === "true");
      for (const field of changed) field.dataset.original = field.value.trim();
      if (title) {
        $("[data-title]", root).textContent = title.value.trim();
        document.title = `${title.value.trim()} · HomeDMS`;
      }
      updateDirty();
      const message = result?.ruleCreated ? "Gespeichert – Regel für diesen Absender angelegt." : "Gespeichert.";
      if (needsReload && !quiet) reload(message);
      else if (!quiet) toast(message, "success", { timeout: 2500 });
      return true;
    } catch (error) {
      toastError(error, "Speichern fehlgeschlagen");
      return false;
    } finally {
      restore();
    }
  }

  // Zusätzliche Felder hinzufügen
  const addField = $("select[data-add-field]", root);
  addField?.addEventListener("change", () => {
    const option = addField.selectedOptions[0];
    if (!option?.value) return;
    const key = option.value;
    const kind = option.dataset.kind ?? "text";
    const row = document.createElement("div");
    row.className = "grid grid-cols-[9rem_1fr_auto] items-center gap-2";
    row.innerHTML = `
      <label class="truncate text-sm text-slate-600 dark:text-slate-300" for="x-${escapeHtml(key)}">${escapeHtml(option.textContent.trim())}</label>
      <input id="x-${escapeHtml(key)}" class="input py-1 text-sm ${kind === "amount" ? "text-right" : ""}" type="${kind === "date" ? "date" : "text"}" ${kind === "amount" ? 'inputmode="decimal" placeholder="0,00"' : ""} data-kind="${kind}" data-field="${escapeHtml(key)}" data-original="" data-added="true" />
      <button type="button" class="btn-icon size-7 text-xs" title="Feld wieder entfernen" aria-label="Feld entfernen"><i class="fa-solid fa-xmark"></i></button>`;
    row.querySelector("button").addEventListener("click", () => {
      row.remove();
      option.hidden = false;
      updateDirty();
    });
    $("[data-extra-fields]", root).append(row);
    option.hidden = true;
    addField.value = "";
    row.querySelector("input").focus();
  });

  // ----------------------------------------------------------------------------------------------
  // Aktionen
  // ----------------------------------------------------------------------------------------------

  async function confirmLeave() {
    if (!isDirty()) return true;
    const ok = await dialogs.confirm({
      title: "Ungespeicherte Änderungen",
      message: "Die Änderungen an den Metadaten wurden noch nicht gespeichert. Trotzdem fortfahren und die Änderungen verwerfen?",
      confirmLabel: "Verwerfen",
      danger: true,
    });
    if (ok) guardActive = false;
    return ok;
  }

  async function confirmAndNext() {
    const button = $("[data-confirm-next]", root);
    if (!button || button.disabled) return;
    const restore = setBusy(button, "Speichert …");
    try {
      if (!(await save({ quiet: true }))) return;
      await api(`/api/documents/${id}/review`, { method: "POST", body: { reviewed: true } });
      guardActive = false;
      if (inboxFilter) {
        const next = root.dataset.next;
        if (next && next !== id) {
          flashAfterReload("Bestätigt – nächstes Dokument.", "success");
          location.href = detailUrl(next);
        } else {
          flashAfterReload("Geschafft – der Posteingang ist leer.", "success");
          location.href = inboxUrl();
        }
      } else {
        reload("Als geprüft markiert.");
      }
    } catch (error) {
      toastError(error, "Bestätigen fehlgeschlagen");
    } finally {
      restore();
    }
  }

  $("[data-confirm-next]", root)?.addEventListener("click", confirmAndNext);

  $("[data-unreview]", root)?.addEventListener("click", async (event) => {
    const restore = setBusy(event.currentTarget, "…");
    try {
      await api(`/api/documents/${id}/review`, { method: "POST", body: { reviewed: false } });
      reload("Wieder zur Prüfung vorgemerkt – das Dokument erscheint im Posteingang.");
    } catch (error) {
      restore();
      toastError(error);
    }
  });

  const REPROCESS = {
    Classify: ["KI-Auswertung wiederholen", "Die KI analysiert das Dokument erneut. Manuell geänderte Felder bleiben erhalten."],
    Ocr: ["OCR wiederholen", "Die Texterkennung läuft erneut, danach folgen KI-Auswertung und Index. Manuell geänderte Felder bleiben erhalten."],
    OcrReview: ["OCR-Qualität prüfen", "Nur OCR-Seiten mit niedriger oder unbekannter Confidence werden mit Tesseract erneut erkannt und anschließend neu indexiert."],
    Embed: ["Semantik-Index erneuern", "Der Index für die Suche nach Bedeutung wird für dieses Dokument neu berechnet."],
    Thumbnail: ["Vorschaubild erneuern", "Das Vorschaubild wird neu erzeugt."],
    Full: ["Komplett neu verarbeiten", "Text, OCR, KI-Auswertung, Vorschaubild und Index werden neu erstellt. Manuell geänderte Felder bleiben erhalten."],
  };

  root.addEventListener("click", async (event) => {
    const button = event.target.closest?.("[data-reprocess]");
    if (!button) return;
    const scope = button.dataset.reprocess;
    const [title, message] = REPROCESS[scope] ?? ["Neu verarbeiten", ""];
    if (scope === "Full" || scope === "Ocr" || scope === "OcrReview") {
      const ok = await dialogs.confirm({ title, message, confirmLabel: "Starten", icon: "fa-rotate" });
      if (!ok) return;
    }
    if (!(await confirmLeave())) return;
    try {
      await api(`/api/documents/${id}/reprocess`, { method: "POST", body: { scope } });
      reload(`${title}: eingereiht. Die Ansicht aktualisiert sich nach Abschluss automatisch.`);
    } catch (error) {
      toastError(error, "Konnte nicht eingereiht werden");
    }
  });

  root.addEventListener("click", async (event) => {
    const button = event.target.closest?.("[data-trash]");
    if (!button) return;
    try {
      await api("/api/documents/bulk", { method: "POST", body: { ids: [id], action: "trash" } });
      guardActive = false;
      flashAfterReload("In den Papierkorb verschoben.", "success");
      if (inboxFilter) location.href = root.dataset.next && root.dataset.next !== id ? detailUrl(root.dataset.next) : inboxUrl();
      else location.href = "/Documents";
    } catch (error) {
      toastError(error, "Konnte nicht gelöscht werden");
    }
  });

  $("[data-restore]", root)?.addEventListener("click", async (event) => {
    const restore = setBusy(event.currentTarget, "…");
    try {
      await api("/api/documents/bulk", { method: "POST", body: { ids: [id], action: "restore" } });
      reload("Dokument wiederhergestellt.");
    } catch (error) {
      restore();
      toastError(error);
    }
  });

  // Vor-/Zurück im Posteingang mit Schutz vor Datenverlust
  for (const link of $$("[data-nav]", root)) {
    link.addEventListener("click", async (event) => {
      if (link.getAttribute("href") === "#") {
        event.preventDefault();
        return;
      }
      if (!isDirty()) return;
      event.preventDefault();
      if (await confirmLeave()) location.href = link.href;
    });
  }

  // ----------------------------------------------------------------------------------------------
  // Tastenkürzel
  // ----------------------------------------------------------------------------------------------

  const group = "Dokument";
  if (inboxFilter) {
    registerShortcut("j", "Nächstes Dokument", () => $('[data-nav="next"]', root)?.click(), { group });
    registerShortcut("k", "Vorheriges Dokument", () => $('[data-nav="prev"]', root)?.click(), { group });
  }
  if (editable) {
    registerShortcut("Control+Enter", inboxFilter ? "Speichern, bestätigen & weiter" : "Speichern & als geprüft markieren", () => confirmAndNext(), { group });
    registerShortcut("Control+s", "Metadaten speichern", () => save(), { group });
    registerShortcut("e", "Titel bearbeiten", () => {
      showTab("meta");
      $('[data-field="title"]', form)?.focus();
    }, { group });
  }
  registerShortcut("t", "Reiter „Text“", () => showTab("text"), { group });

  // ----------------------------------------------------------------------------------------------
  // Während der Verarbeitung: Status beobachten und nach Abschluss neu laden
  // ----------------------------------------------------------------------------------------------

  if (root.dataset.processing === "true") {
    const banner = $("[data-processing-banner] > div", root);
    const STATUS = { Pending: "wartet", Processing: "in Arbeit", Searchable: "durchsuchbar", Completed: "fertig", Failed: "fehlgeschlagen" };
    const AI = { Pending: "ausstehend", Completed: "fertig", Failed: "fehlgeschlagen", Disabled: "deaktiviert", Unavailable: "nicht erreichbar", Skipped: "übersprungen" };
    const started = Date.now();
    let notified = false;
    let stop = null;
    const check = async () => {
      let status;
      try {
        status = await api(`/api/documents/${id}/status`);
      } catch (error) {
        if (error.status === 404) stop?.();
        return;
      }
      const busy = status.status === "Pending" || status.status === "Processing" || status.aiStatus === "Pending";
      if (banner) {
        banner.textContent = `Dieses Dokument wird gerade verarbeitet (Text: ${STATUS[status.status] ?? status.status}, KI: ${AI[status.aiStatus] ?? status.aiStatus}). Die Ansicht aktualisiert sich automatisch.`;
      }
      if (busy && Date.now() - started < 30 * 60 * 1000) return;
      stop?.();
      if (isDirty()) {
        if (!notified) {
          notified = true;
          toast("Die Verarbeitung ist abgeschlossen. Neu laden, um die Ergebnisse zu sehen (Ihre ungespeicherten Änderungen gehen dabei verloren).", "info", {
            timeout: 0,
            action: { label: "Neu laden", onClick: () => reload() },
          });
        }
        return;
      }
      if (busy) return;
      reload(status.status === "Failed" ? "Die Verarbeitung ist fehlgeschlagen – Details siehe Hinweis." : "Verarbeitung abgeschlossen – Ansicht aktualisiert.", status.status === "Failed" ? "error" : "success");
    };
    stop = poll(check, 3000, { immediate: false });
  }

  updateDirty();
  if (location.hash.length > 1) showTab(location.hash.slice(1));
}
