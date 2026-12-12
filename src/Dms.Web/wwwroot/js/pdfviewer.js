// PDF-Ansicht auf Basis von pdf.js (lokal ausgeliefert, kein CDN): Seitenwechsel, Zoom, Drehen, Vollbild,
// Seitenübersicht und Suche mit Hervorhebung. Wird von details.js bei Bedarf geladen.
import { $, $$, formatNumber, registerShortcut } from "./core.js";

const LIB = "/lib/pdfjs";

/**
 * Zerlegt eine DMS-Suchanfrage wie die Suche selbst in Begriffe für die Hervorhebung: „Phrasen“ bleiben zusammen,
 * Filter (auch kategorie:"Wert mit Leerzeichen") und Ausschlüsse (-wort, -"Phrase") entfallen.
 */
export function highlightTerms(query) {
  if (!query) return [];
  const terms = [];
  const token = /(-?)["„“”]([^"“”]*)["“”]?|(\S*?:"[^"]*"?\S*|\S+)/gu;
  for (const [, minus, phrase, word] of query.matchAll(token)) {
    if (phrase !== undefined) {
      if (!minus && phrase.trim().length > 1) terms.push(phrase.trim());
      continue;
    }
    if (word.startsWith("-") || /^[\p{L}_]+:./u.test(word)) continue;
    const cleaned = word.replace(/^[^\p{L}\p{N}]+|[^\p{L}\p{N}]+$/gu, "");
    if (cleaned.length > 1 && !/^(und|oder|and|or|not|der|die|das)$/i.test(cleaned)) terms.push(cleaned);
  }
  return [...new Set(terms)];
}

/**
 * Erstellt die Ansicht im Abschnitt [data-viewer-section].
 * @returns {{ ready: Promise<void>, goToPage(n:number):void, find(query:string|string[], options?:{phrase?:boolean}):void, get pageCount():number }}
 */
export function createPdfViewer(section, { url, page = 1, query = "", onPageChange = null }) {
  const frame = $("[data-pdf-frame]", section);
  const container = $("[data-pdf-container]", section);
  const loading = $("[data-pdf-loading]", section);
  const thumbs = $("[data-pdf-thumbs]", section);
  const control = (name) => $(`[data-pdf="${name}"]`, section);
  const pageInput = control("page");
  const findInput = control("find");
  const matches = control("matches");

  let viewer = null;
  let eventBus = null;
  let pdfDocument = null;
  let pendingPage = page;
  let currentQuery = null;

  const api = {
    ready: null,
    get pageCount() {
      return pdfDocument?.numPages ?? 0;
    },
    goToPage(number) {
      const target = Number(number);
      if (!viewer || !pdfDocument) {
        pendingPage = target;
        return;
      }
      if (target >= 1 && target <= pdfDocument.numPages) viewer.currentPageNumber = target;
    },
    find(value, { phrase = false, again = false, previous = false } = {}) {
      if (!eventBus) return;
      const queryValue = Array.isArray(value) ? value : phrase ? value : highlightTerms(value);
      const empty = Array.isArray(queryValue) ? queryValue.length === 0 : !String(queryValue).trim();
      currentQuery = empty ? null : queryValue;
      if (empty) {
        matches.textContent = "";
        eventBus.dispatch("findbarclose", { source: api });
        return;
      }
      eventBus.dispatch("find", {
        source: api,
        type: again ? "again" : "",
        query: queryValue,
        caseSensitive: false,
        entireWord: false,
        highlightAll: true,
        findPrevious: previous,
        matchDiacritics: false,
      });
    },
  };

  api.ready = (async () => {
    // Reihenfolge wichtig: pdf_viewer.mjs erwartet globalThis.pdfjsLib, das pdf.min.mjs beim Laden setzt.
    const pdfjsLib = await import(`${LIB}/build/pdf.min.mjs`);
    const viewerLib = await import(`${LIB}/web/pdf_viewer.mjs`);
    pdfjsLib.GlobalWorkerOptions.workerSrc = `${LIB}/build/pdf.worker.min.mjs`;

    eventBus = new viewerLib.EventBus();
    const linkService = new viewerLib.PDFLinkService({ eventBus, externalLinkTarget: viewerLib.LinkTarget.BLANK, externalLinkRel: "noopener noreferrer nofollow" });
    const findController = new viewerLib.PDFFindController({ eventBus, linkService, updateMatchesCountOnProgress: true });
    viewer = new viewerLib.PDFViewer({
      container,
      eventBus,
      linkService,
      findController,
      textLayerMode: 1,
      removePageBorders: false,
      maxCanvasPixels: 2 ** 25,
    });
    linkService.setViewer(viewer);

    eventBus.on("pagesinit", () => {
      viewer.currentScaleValue = "page-width";
      if (pendingPage > 1) api.goToPage(pendingPage);
      if (query) {
        findInput.value = query;
        api.find(query);
      }
    });
    eventBus.on("pagechanging", ({ pageNumber }) => {
      pageInput.value = pageNumber;
      markThumb(pageNumber);
      onPageChange?.(pageNumber);
    });
    eventBus.on("updatefindmatchescount", ({ matchesCount }) => showMatches(matchesCount));
    eventBus.on("updatefindcontrolstate", ({ state, matchesCount }) => {
      // FindState: 0 gefunden, 1 nicht gefunden, 2 umgebrochen, 3 läuft
      if (state === 1) matches.textContent = "keine Treffer";
      else showMatches(matchesCount, state === 2);
    });

    try {
      const task = pdfjsLib.getDocument({
        url,
        cMapUrl: `${LIB}/cmaps/`,
        cMapPacked: true,
        standardFontDataUrl: `${LIB}/standard_fonts/`,
        wasmUrl: `${LIB}/wasm/`,
        iccUrl: `${LIB}/iccs/`,
        isEvalSupported: false,
        enableXfa: false,
        withCredentials: true,
      });
      task.onPassword = () => {
        task.destroy();
        throw new Error("Das PDF ist passwortgeschützt und kann hier nicht angezeigt werden. Bitte die Originaldatei herunterladen.");
      };
      pdfDocument = await task.promise;
    } catch (error) {
      loading.innerHTML = "";
      const message = document.createElement("div");
      message.className = "alert alert-warning m-6 max-w-lg";
      message.innerHTML = '<i class="fa-solid fa-triangle-exclamation mt-0.5"></i><div></div>';
      message.lastElementChild.textContent =
        error?.name === "PasswordException" || /passwort/i.test(error?.message ?? "")
          ? "Das PDF ist passwortgeschützt und kann hier nicht angezeigt werden. Bitte die Originaldatei herunterladen."
          : `Die Vorschau konnte nicht geladen werden (${error?.message ?? "unbekannter Fehler"}). Die Datei lässt sich über „Datei“ herunterladen.`;
      loading.append(message);
      loading.classList.add("bg-slate-100", "dark:bg-slate-900");
      throw error;
    }

    viewer.setDocument(pdfDocument);
    linkService.setDocument(pdfDocument, null);
    control("pages").textContent = formatNumber(pdfDocument.numPages);
    pageInput.max = pdfDocument.numPages;
    loading.remove();
    if (pdfDocument.numPages > 1 && window.matchMedia("(min-width: 1280px)").matches && pdfDocument.numPages <= 200) toggleThumbs(true);
  })();

  // ----------------------------------------------------------------------------------------------
  // Werkzeugleiste
  // ----------------------------------------------------------------------------------------------

  function showMatches(count, wrapped = false) {
    if (!count || !count.total) {
      matches.textContent = currentQuery ? "…" : "";
      return;
    }
    matches.textContent = `${formatNumber(count.current)} / ${formatNumber(count.total)}${wrapped ? " ↺" : ""}`;
  }

  control("prev")?.addEventListener("click", () => viewer?.previousPage());
  control("next")?.addEventListener("click", () => viewer?.nextPage());
  pageInput?.addEventListener("change", () => api.goToPage(pageInput.value));
  pageInput?.addEventListener("keydown", (event) => {
    if (event.key === "Enter") {
      event.preventDefault();
      api.goToPage(pageInput.value);
      container.focus();
    }
  });
  control("zoom-in")?.addEventListener("click", () => viewer?.increaseScale());
  control("zoom-out")?.addEventListener("click", () => viewer?.decreaseScale());
  control("fit")?.addEventListener("click", () => {
    if (!viewer) return;
    viewer.currentScaleValue = viewer.currentScaleValue === "page-width" ? "page-fit" : "page-width";
    control("fit").title = viewer.currentScaleValue === "page-width" ? "Ganze Seite" : "Seitenbreite";
  });
  control("rotate")?.addEventListener("click", () => {
    if (viewer) viewer.pagesRotation = (viewer.pagesRotation + 90) % 360;
  });
  control("fullscreen")?.addEventListener("click", toggleFullscreen);
  control("thumbs")?.addEventListener("click", () => toggleThumbs());

  let findTimer = null;
  findInput?.addEventListener("input", () => {
    clearTimeout(findTimer);
    findTimer = setTimeout(() => api.find(findInput.value), 250);
  });
  findInput?.addEventListener("keydown", (event) => {
    if (event.key === "Enter") {
      event.preventDefault();
      api.find(findInput.value, { again: true, previous: event.shiftKey });
    } else if (event.key === "Escape" && findInput.value) {
      event.preventDefault();
      event.stopPropagation();
      findInput.value = "";
      api.find("");
    }
  });
  control("find-next")?.addEventListener("click", () => api.find(findInput.value, { again: true }));
  control("find-prev")?.addEventListener("click", () => api.find(findInput.value, { again: true, previous: true }));

  function toggleFullscreen() {
    if (document.fullscreenElement) {
      document.exitFullscreen?.();
      return;
    }
    section.requestFullscreen?.().catch(() => {
      // z. B. in eingebetteten Ansichten nicht erlaubt – dann bleibt die normale Ansicht
    });
  }
  document.addEventListener("fullscreenchange", () => {
    const active = document.fullscreenElement === section;
    frame.classList.toggle("lg:h-[calc(100vh-8.5rem)]", !active);
    frame.classList.toggle("h-[70vh]", !active);
    frame.classList.toggle("h-[calc(100vh-3.25rem)]", active);
    const icon = $("i", control("fullscreen"));
    icon?.classList.toggle("fa-expand", !active);
    icon?.classList.toggle("fa-compress", active);
    requestAnimationFrame(() => {
      if (viewer && typeof viewer.currentScaleValue === "string") viewer.currentScaleValue = viewer.currentScaleValue;
    });
  });

  // Tastatur: nur wenn der Fokus nicht in einem Eingabefeld liegt (registerShortcut prüft das)
  registerShortcut("f", "Vollbild der Vorschau", toggleFullscreen, { group: "Dokumentansicht" });
  registerShortcut("+", "Vergrößern", () => viewer?.increaseScale(), { group: "Dokumentansicht" });
  registerShortcut("-", "Verkleinern", () => viewer?.decreaseScale(), { group: "Dokumentansicht" });
  registerShortcut("n", "Nächste Seite", () => viewer?.nextPage(), { group: "Dokumentansicht" });
  registerShortcut("p", "Vorherige Seite", () => viewer?.previousPage(), { group: "Dokumentansicht" });
  registerShortcut("s", "Im Dokument suchen", () => {
    findInput?.focus();
    findInput?.select();
  }, { group: "Dokumentansicht" });

  // ----------------------------------------------------------------------------------------------
  // Seitenübersicht (Miniaturen werden erst gerendert, wenn sie sichtbar werden)
  // ----------------------------------------------------------------------------------------------

  let thumbsBuilt = false;
  let thumbObserver = null;

  function toggleThumbs(force) {
    const show = force ?? thumbs.classList.contains("hidden");
    thumbs.classList.toggle("hidden", !show);
    control("thumbs")?.setAttribute("aria-pressed", String(show));
    if (show) buildThumbs();
    requestAnimationFrame(() => {
      if (viewer && typeof viewer.currentScaleValue === "string") viewer.currentScaleValue = viewer.currentScaleValue;
    });
  }

  async function buildThumbs() {
    if (thumbsBuilt) return;
    await api.ready.catch(() => null);
    if (!pdfDocument || thumbsBuilt) return;
    thumbsBuilt = true;
    thumbObserver = new IntersectionObserver(
      (entries) => {
        for (const entry of entries) {
          if (!entry.isIntersecting) continue;
          thumbObserver.unobserve(entry.target);
          renderThumb(entry.target).catch(() => entry.target.classList.add("opacity-50"));
        }
      },
      { root: thumbs, rootMargin: "200px 0px" },
    );
    const fragment = document.createDocumentFragment();
    for (let number = 1; number <= pdfDocument.numPages; number++) {
      const button = document.createElement("button");
      button.type = "button";
      button.className = "pdf-thumb";
      button.dataset.page = number;
      button.title = `Seite ${number}`;
      button.setAttribute("aria-label", `Seite ${number}`);
      button.innerHTML = `<div class="aspect-[1/1.414] rounded bg-white dark:bg-slate-700"></div><span class="muted mt-1 block text-center text-xs">${number}</span>`;
      button.addEventListener("click", () => api.goToPage(number));
      fragment.append(button);
      thumbObserver.observe(button);
    }
    thumbs.append(fragment);
    markThumb(viewer.currentPageNumber);
  }

  async function renderThumb(button) {
    const pdfPage = await pdfDocument.getPage(Number(button.dataset.page));
    const base = pdfPage.getViewport({ scale: 1, rotation: pdfPage.rotate });
    const scale = (110 * (window.devicePixelRatio || 1)) / base.width;
    const viewport = pdfPage.getViewport({ scale, rotation: pdfPage.rotate });
    const canvas = document.createElement("canvas");
    canvas.width = Math.ceil(viewport.width);
    canvas.height = Math.ceil(viewport.height);
    await pdfPage.render({ canvas, canvasContext: canvas.getContext("2d"), viewport }).promise;
    button.firstElementChild.replaceWith(canvas);
    pdfPage.cleanup();
  }

  function markThumb(number) {
    if (!thumbsBuilt) return;
    for (const thumb of $$(".pdf-thumb", thumbs)) {
      const active = Number(thumb.dataset.page) === number;
      thumb.classList.toggle("active", active);
      if (active && !thumbs.classList.contains("hidden")) thumb.scrollIntoView({ block: "nearest" });
    }
  }

  return api;
}
