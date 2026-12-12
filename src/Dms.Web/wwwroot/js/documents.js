// Dokumentliste, Papierkorb und Posteingang: Auswahl, Sammelaktionen, Ansichtswechsel, gespeicherte Suchen,
// Facetten und Schnellbestätigung im Posteingang.
import { $, $$, api, dialogs, flashAfterReload, formatNumber, registerShortcut, toast, toastError } from "./core.js";

const root = $("[data-documents]") ?? $("[data-inbox-page]");
if (root) init(root);

function init(root) {
  const isInbox = root.hasAttribute("data-inbox-page");
  const boxes = () => $$("[data-select]", root);
  const selectedIds = () => [...new Set(boxes().filter((box) => box.checked).map((box) => box.value))];

  // -------------------------------------------------------------------------------------------
  // Auswahl (Liste und Kacheln enthalten dieselben IDs – Häkchen werden synchron gehalten)
  // -------------------------------------------------------------------------------------------

  function syncTwins(changed) {
    for (const box of boxes()) if (box !== changed && box.value === changed.value) box.checked = changed.checked;
  }

  function updateSelection() {
    const ids = selectedIds();
    for (const bar of $$("[data-bulkbar]", root)) bar.classList.toggle("hidden", ids.length === 0);
    for (const count of $$("[data-selected-count]", root)) count.textContent = formatNumber(ids.length);
    const total = new Set(boxes().map((box) => box.value)).size;
    for (const all of $$("[data-select-all]", root)) {
      all.checked = ids.length > 0 && ids.length === total;
      all.indeterminate = ids.length > 0 && ids.length < total;
    }
  }

  let lastBox = null;
  root.addEventListener("click", (event) => {
    const box = event.target.closest?.("[data-select]");
    if (!box) return;
    if (event.shiftKey && lastBox && lastBox !== box) {
      // Bereichsauswahl innerhalb derselben Ansicht
      const scope = box.closest("[data-view]") ?? root;
      const list = $$("[data-select]", scope);
      const from = list.indexOf(lastBox);
      const to = list.indexOf(box);
      if (from >= 0 && to >= 0) {
        for (const other of list.slice(Math.min(from, to), Math.max(from, to) + 1)) {
          other.checked = box.checked;
          syncTwins(other);
        }
      }
    }
    lastBox = box;
  });

  root.addEventListener("change", (event) => {
    const target = event.target;
    if (target.matches("[data-select]")) {
      syncTwins(target);
      updateSelection();
    } else if (target.matches("[data-select-all]")) {
      for (const box of boxes()) box.checked = target.checked;
      updateSelection();
    } else if (target.matches("select[data-bulk-edit]")) {
      bulkEdit(target);
    } else if (target.matches("select[data-bulk-reprocess]")) {
      bulkReprocess(target);
    }
  });

  for (const button of $$("[data-select-none]", root)) {
    button.addEventListener("click", () => {
      for (const box of boxes()) box.checked = false;
      updateSelection();
    });
  }

  // Zurück-Navigation kann Häkchen wiederherstellen – Leiste passend einblenden.
  window.addEventListener("pageshow", updateSelection);
  updateSelection();

  // -------------------------------------------------------------------------------------------
  // Sammelaktionen
  // -------------------------------------------------------------------------------------------

  const plural = (count, one, many) => `${formatNumber(count)} ${count === 1 ? one : many}`;
  const MESSAGES = {
    review: (n) => `${plural(n, "Dokument", "Dokumente")} als geprüft markiert.`,
    unreview: (n) => `${plural(n, "Dokument", "Dokumente")} wieder zur Prüfung vorgemerkt.`,
    trash: (n) => `${plural(n, "Dokument", "Dokumente")} in den Papierkorb verschoben.`,
    restore: (n) => `${plural(n, "Dokument", "Dokumente")} wiederhergestellt.`,
    purge: (n) => `${plural(n, "Dokument", "Dokumente")} endgültig gelöscht.`,
    reprocess: (n) => `${plural(n, "Dokument", "Dokumente")} zur erneuten Verarbeitung eingereiht.`,
    "add-tag": (n) => `Tag bei ${plural(n, "Dokument", "Dokumenten")} hinzugefügt.`,
    edit: (n) => `${plural(n, "Dokument", "Dokumente")} geändert.`,
  };

  async function runBulk(action, extra = {}, trigger = null) {
    const ids = selectedIds();
    if (!ids.length) {
      toast("Bitte zuerst Dokumente auswählen.", "warning");
      return;
    }
    if (trigger) trigger.disabled = true;
    try {
      const result = await api("/api/documents/bulk", { method: "POST", body: { ids, action, ...extra } });
      const count = result?.count ?? 0;
      const message = MESSAGES[action]?.(count) ?? "Erledigt.";
      if (result?.errors?.length) flashAfterReload(`${message} Nicht übernommen: ${result.errors.join(" · ")}`, "warning");
      else flashAfterReload(message, "success");
      location.reload();
    } catch (error) {
      toastError(error, "Aktion fehlgeschlagen");
      if (trigger) trigger.disabled = false;
    }
  }

  root.addEventListener("click", async (event) => {
    const ask = event.target.closest?.("[data-ask-selection]");
    if (ask) {
      await askAssistant(Number(ask.dataset.askSelection) || 100);
      return;
    }
    const button = event.target.closest?.("[data-bulk]");
    if (!button) return;
    const action = button.dataset.bulk;
    if (action === "add-tag") {
      const tag = await dialogs.prompt({
        title: "Tag hinzufügen",
        message: `Der Tag wird bei ${plural(selectedIds().length, "Dokument", "Dokumenten")} ergänzt; vorhandene Tags bleiben erhalten.`,
        label: "Tag",
        placeholder: "z. B. Steuer 2024",
        confirmLabel: "Hinzufügen",
        maxLength: 100,
        icon: "fa-tag",
        inputAttributes: { "data-tag-suggest": "" },
      });
      if (tag) runBulk("add-tag", { tag }, button);
      return;
    }
    runBulk(action, {}, button);
  });

  // Der Assistent erhält die Auswahl über die Adresse; mehr als die Obergrenze würde die URL sprengen.
  async function askAssistant(limit) {
    const ids = selectedIds();
    if (ids.length === 0) return;
    if (ids.length > limit) {
      const ok = await dialogs.confirm({
        title: "Assistent fragen",
        message: `Der Assistent kann höchstens ${formatNumber(limit)} Dokumente gezielt befragen. Mit den ersten ${formatNumber(limit)} von ${formatNumber(ids.length)} ausgewählten fortfahren?`,
        confirmLabel: "Fortfahren",
        icon: "fa-comments",
      });
      if (!ok) return;
    }
    location.href = `/Assistant?ids=${ids.slice(0, limit).join(",")}`;
  }

  async function bulkEdit(select) {
    const value = select.value;
    if (!value) return;
    const label = select.selectedOptions[0]?.textContent?.trim() ?? value;
    const fieldName = select.dataset.bulkEdit === "category" ? "Kategorie" : "Dokumenttyp";
    const ok = await dialogs.confirm({
      title: `${fieldName} setzen`,
      message: `${fieldName} „${label}“ für ${plural(selectedIds().length, "Dokument", "Dokumente")} setzen? Die Änderung gilt als manuelle Korrektur und wird von späteren KI-Analysen nicht überschrieben.`,
      confirmLabel: "Übernehmen",
    });
    if (ok) await runBulk("edit", { values: { [select.dataset.bulkEdit]: value } }, select);
    select.value = "";
  }

  async function bulkReprocess(select) {
    const scope = select.value;
    if (!scope) return;
    const label = select.selectedOptions[0]?.textContent?.trim() ?? scope;
    const ok = await dialogs.confirm({
      title: "Neu verarbeiten",
      message: `${plural(selectedIds().length, "Dokument", "Dokumente")} neu verarbeiten (${label})? Die Jobs laufen im Hintergrund; manuell korrigierte Felder bleiben erhalten.`,
      confirmLabel: "Einreihen",
      icon: "fa-rotate",
    });
    if (ok) await runBulk("reprocess", { scope }, select);
    select.value = "";
  }

  // -------------------------------------------------------------------------------------------
  // Listen- oder Kachelansicht (wird pro Browser gemerkt)
  // -------------------------------------------------------------------------------------------

  const VIEW_KEY = "dms-documents-view";
  const views = $$("[data-view]", root);
  if (views.length) {
    const setView = (view) => {
      for (const element of views) element.classList.toggle("hidden", element.dataset.view !== view);
      for (const toggle of $$("[data-view-toggle]", root)) {
        const active = toggle.dataset.viewToggle === view;
        toggle.setAttribute("aria-pressed", String(active));
        toggle.classList.toggle("text-brand-600", active);
        toggle.classList.toggle("dark:text-brand-300", active);
      }
      try {
        localStorage.setItem(VIEW_KEY, view);
      } catch {
        // ohne localStorage gilt die Standardansicht
      }
    };
    let stored = "list";
    try {
      stored = localStorage.getItem(VIEW_KEY) === "grid" ? "grid" : "list";
    } catch {
      stored = "list";
    }
    setView(stored);
    for (const toggle of $$("[data-view-toggle]", root)) toggle.addEventListener("click", () => setView(toggle.dataset.viewToggle));
  }

  // -------------------------------------------------------------------------------------------
  // Suche speichern
  // -------------------------------------------------------------------------------------------

  $("[data-save-search]", root)?.addEventListener("click", async () => {
    const params = new URLSearchParams(location.search);
    params.delete("page");
    const query = params.toString();
    if (!query) {
      toast("Bitte zuerst einen Suchbegriff eingeben oder Filter wählen – dann kann die Suche gespeichert werden.", "info");
      return;
    }
    const suggestion = (params.get("q") ?? "").slice(0, 100);
    const result = await dialogs.prompt({
      title: "Suche speichern",
      message: "Gespeicherte Suchen erscheinen in der Dokumentliste unter dem Lesezeichen-Symbol und auf Wunsch auf der Startseite – stets mit aktuellen Treffern.",
      label: "Name",
      value: suggestion,
      placeholder: "z. B. Offene Rechnungen 2024",
      confirmLabel: "Speichern",
      maxLength: 100,
      icon: "fa-bookmark",
      checkbox: { label: "Auf der Startseite anzeigen", checked: true },
    });
    if (!result) return;
    try {
      await api("/api/searches", { method: "POST", body: { name: result.value, query, showOnDashboard: result.checked } });
      toast(`Suche „${result.value}“ gespeichert.`, "success");
    } catch (error) {
      toastError(error, "Speichern fehlgeschlagen");
    }
  });

  // -------------------------------------------------------------------------------------------
  // Facetten auf- und zuklappen
  // -------------------------------------------------------------------------------------------

  root.addEventListener("click", (event) => {
    const more = event.target.closest?.("[data-facet-more]");
    if (!more) return;
    const facet = more.closest("[data-facet]");
    const extras = $$('[data-facet-extra="true"]', facet);
    const expand = extras.some((item) => item.classList.contains("hidden"));
    for (const item of extras) item.classList.toggle("hidden", !expand && !item.querySelector(".fa-square-check"));
    more.textContent = expand ? "Weniger anzeigen" : `Mehr anzeigen (${extras.length})`;
  });

  // -------------------------------------------------------------------------------------------
  // Posteingang: Schnellbestätigung ohne Seitenwechsel
  // -------------------------------------------------------------------------------------------

  if (isInbox) {
    root.addEventListener("click", async (event) => {
      const button = event.target.closest?.("[data-quick-review]");
      if (!button) return;
      const id = button.dataset.quickReview;
      const item = button.closest("[data-inbox-item]");
      button.disabled = true;
      try {
        await api(`/api/documents/${id}/review`, { method: "POST", body: { reviewed: true } });
        item?.classList.add("transition", "duration-300", "opacity-0");
        setTimeout(() => {
          item?.remove();
          updateSelection();
          const badge = $('[data-live="inbox"]');
          if (badge) {
            const next = Math.max(0, (Number(badge.textContent.replace(/\D/g, "")) || 1) - 1);
            badge.textContent = formatNumber(next);
            badge.hidden = next === 0;
          }
          if (!$$("[data-inbox-item]", root).length) location.reload();
        }, 300);
        toast("Als geprüft markiert.", "success", {
          timeout: 6000,
          action: {
            label: "Rückgängig",
            onClick: async () => {
              try {
                await api(`/api/documents/${id}/review`, { method: "POST", body: { reviewed: false } });
                location.reload();
              } catch (error) {
                toastError(error);
              }
            },
          },
        });
      } catch (error) {
        button.disabled = false;
        toastError(error, "Bestätigen fehlgeschlagen");
      }
    });

    // Tastatur: j/k bewegen den Fokus durch die Einträge, Enter öffnet, x wählt aus
    const items = () => $$("[data-inbox-item]", root);
    let cursor = -1;
    const focusItem = (index) => {
      const list = items();
      if (!list.length) return;
      cursor = Math.max(0, Math.min(list.length - 1, index));
      for (const [i, element] of list.entries()) element.classList.toggle("ring-2", i === cursor);
      list[cursor].classList.add("ring-inset", "ring-brand-400");
      list[cursor].scrollIntoView({ block: "nearest" });
    };
    registerShortcut("j", "Nächster Eintrag", () => focusItem(cursor + 1));
    registerShortcut("k", "Vorheriger Eintrag", () => focusItem(cursor - 1));
    registerShortcut("Enter", "Eintrag prüfen", () => {
      const link = items()[cursor]?.querySelector("a.btn-secondary, a[href]");
      if (link) location.href = link.href;
    });
    registerShortcut("x", "Eintrag auswählen", () => {
      const box = items()[cursor]?.querySelector("[data-select]");
      if (!box) return;
      box.checked = !box.checked;
      updateSelection();
    });
  } else if ($("#search-form")) {
    const searchInput = $('#search-form input[name="q"]');
    registerShortcut("v", "Liste/Kacheln umschalten", () => {
      const grid = $('[data-view="grid"]', root);
      $(`[data-view-toggle="${grid?.classList.contains("hidden") ? "grid" : "list"}"]`, root)?.click();
    });
    if (searchInput) registerShortcut("s", "Suchfeld der Liste fokussieren", () => searchInput.focus());
  }
}
