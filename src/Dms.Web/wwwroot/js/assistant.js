// Dokumentenassistent: Fragen per NDJSON-Strom stellen, Antworten mit Quellenverweisen [n] darstellen,
// Auswertungen (Summen/Anzahlen) als Tabelle, Abbrechen, Verlauf je Browser-Tab (sessionStorage).
import { $, $$, copyText, csrfToken, dialogs, escapeHtml, formatDate, formatDuration, formatMoney, formatNumber, registerShortcut, toast } from "./core.js";

const root = $("[data-assistant]");
if (root) init(root);

function init(root) {
  const log = $("[data-chat-log]", root);
  const empty = $("[data-chat-empty]", root);
  const form = $("form[data-chat-form]", root);
  const input = $("[data-chat-input]", root);
  const send = $("[data-chat-send]", root);
  const stop = $("[data-chat-stop]", root);
  const scope = (root.dataset.scope ?? "").split(",").map((value) => value.trim()).filter(Boolean);
  const storageKey = `dms-assistant:${scope.length ? scope.slice().sort().join(",") : "alle"}`;
  const MAX_STORED = 40;

  /** @type {Array<{role:"user"|"assistant", content:string, sources?:any[], analytics?:any, notices?:string[], meta?:any, error?:string, aborted?:boolean}>} */
  let messages = [];
  let controller = null;
  let stickToBottom = true;

  // ----------------------------------------------------------------------------------------------
  // Verlauf
  // ----------------------------------------------------------------------------------------------

  function persist() {
    try {
      sessionStorage.setItem(storageKey, JSON.stringify(messages.slice(-MAX_STORED)));
    } catch {
      // Speicher voll oder deaktiviert – der Verlauf gilt dann nur bis zum Neuladen.
    }
  }

  function restore() {
    try {
      const stored = JSON.parse(sessionStorage.getItem(storageKey) ?? "[]");
      if (Array.isArray(stored)) messages = stored.filter((message) => message && (message.role === "user" || message.role === "assistant"));
    } catch {
      messages = [];
    }
  }

  // ----------------------------------------------------------------------------------------------
  // Darstellung
  // ----------------------------------------------------------------------------------------------

  log.addEventListener("scroll", () => {
    stickToBottom = log.scrollHeight - log.scrollTop - log.clientHeight < 80;
  });

  function scrollToBottom(force = false) {
    if (force || stickToBottom) log.scrollTop = log.scrollHeight;
  }

  function updateEmpty() {
    empty.hidden = messages.length > 0;
  }

  function renderUser(message) {
    const wrapper = document.createElement("div");
    wrapper.className = "flex justify-end";
    wrapper.innerHTML = `<div class="chat-bubble chat-user whitespace-pre-wrap break-words"></div>`;
    wrapper.firstElementChild.textContent = message.content;
    log.append(wrapper);
    return wrapper;
  }

  function renderAssistant(message) {
    const wrapper = document.createElement("div");
    wrapper.className = "flex gap-3";
    wrapper.innerHTML = `
      <div class="mt-1 flex size-8 shrink-0 items-center justify-center rounded-full bg-brand-50 text-brand-600 dark:bg-brand-900/40 dark:text-brand-300" aria-hidden="true"><i class="fa-solid fa-robot text-sm"></i></div>
      <div class="chat-bubble chat-assistant min-w-0 flex-1">
        <div data-notices class="space-y-2"></div>
        <div data-analytics></div>
        <div class="prose-answer break-words" data-answer></div>
        <div data-sources></div>
        <div class="muted mt-2 flex flex-wrap items-center gap-x-3 gap-y-1 text-xs" data-meta></div>
      </div>`;
    log.append(wrapper);
    updateAssistant(wrapper, message);
    return wrapper;
  }

  function updateAssistant(wrapper, message, { streaming = false } = {}) {
    const notices = $("[data-notices]", wrapper);
    notices.innerHTML = (message.notices ?? [])
      .map((notice) => `<div class="alert alert-info py-2 text-xs"><i class="fa-solid fa-circle-info mt-0.5"></i><div>${escapeHtml(notice)}</div></div>`)
      .join("");
    $("[data-analytics]", wrapper).innerHTML = message.analytics ? renderAnalytics(message.analytics) : "";

    const answer = $("[data-answer]", wrapper);
    if (message.content) answer.innerHTML = renderMarkdown(message.content, message.sources ?? []);
    else if (streaming && !message.error) answer.innerHTML = `<p class="muted"><i class="fa-solid fa-ellipsis fa-fade mr-1"></i>${message.sources?.length ? "Formuliere Antwort …" : "Suche in Ihren Dokumenten …"}</p>`;
    else answer.innerHTML = "";
    if (streaming && message.content) answer.insertAdjacentHTML("beforeend", '<span class="ml-0.5 inline-block h-4 w-1.5 animate-pulse rounded-sm bg-brand-500 align-text-bottom"></span>');
    if (message.error) answer.insertAdjacentHTML("beforeend", `<div class="alert alert-error mt-2 py-2 text-xs"><i class="fa-solid fa-triangle-exclamation mt-0.5"></i><div>${escapeHtml(message.error)}</div></div>`);
    if (message.aborted) answer.insertAdjacentHTML("beforeend", '<p class="muted mt-1 text-xs italic">(abgebrochen)</p>');

    $("[data-sources]", wrapper).innerHTML = message.sources?.length ? renderSources(message.sources, message.content ?? "") : "";

    const meta = $("[data-meta]", wrapper);
    meta.innerHTML = "";
    if (!streaming) {
      const parts = [];
      if (message.meta?.model) parts.push(`<span title="Sprachmodell"><i class="fa-solid fa-microchip mr-1"></i>${escapeHtml(message.meta.model)}</span>`);
      if (message.meta?.durationMs) parts.push(`<span title="Antwortzeit"><i class="fa-regular fa-clock mr-1"></i>${formatDuration(message.meta.durationMs)}</span>`);
      if (message.meta?.evalTokens) parts.push(`<span title="Erzeugte Token">${formatNumber(message.meta.evalTokens)} Token</span>`);
      meta.innerHTML = parts.join("");
      if (message.content) {
        const copy = document.createElement("button");
        copy.type = "button";
        copy.className = "ml-auto inline-flex items-center gap-1 hover:text-brand-600";
        copy.innerHTML = '<i class="fa-regular fa-copy"></i>Kopieren';
        copy.addEventListener("click", async () => {
          const ok = await copyText(stripCitations(message.content));
          toast(ok ? "Antwort kopiert." : "Kopieren nicht möglich.", ok ? "success" : "warning", { timeout: 2000 });
        });
        meta.append(copy);
      }
    }
  }

  function renderAll() {
    for (const element of $$(":scope > :not([data-chat-empty])", log)) element.remove();
    for (const message of messages) (message.role === "user" ? renderUser : renderAssistant)(message);
    updateEmpty();
    scrollToBottom(true);
  }

  // ----------------------------------------------------------------------------------------------
  // Quellen und Auswertungen
  // ----------------------------------------------------------------------------------------------

  const RETRIEVAL = { semantic: "Bedeutung", fulltext: "Volltext", hybrid: "Volltext + Bedeutung", analytics: "Auswertung", scope: "Auswahl" };
  const sourceUrl = (source) => `/Documents/${encodeURIComponent(source.documentId)}${source.page ? `?page=${source.page}` : ""}`;

  function renderSources(sources, content) {
    const cited = new Set([...content.matchAll(/\[(\d+(?:\s*,\s*\d+)*)\]/g)].flatMap((match) => match[1].split(",").map((n) => Number(n.trim()))));
    const items = sources
      .map((source) => {
        const isCited = cited.has(source.number);
        const details = [source.documentDate ? formatDate(source.documentDate) : null, source.correspondent, source.page ? `Seite ${source.page}` : null].filter(Boolean).map(escapeHtml).join(" · ");
        return `<li class="${isCited || !cited.size ? "" : "opacity-60"}">
          <details class="group rounded-lg border border-slate-200 dark:border-slate-700">
            <summary class="flex cursor-pointer items-center gap-2 px-2.5 py-1.5">
              <span class="cite">${source.number}</span>
              <a class="min-w-0 flex-1 truncate font-medium text-brand-700 hover:underline dark:text-brand-300" href="${sourceUrl(source)}">${escapeHtml(source.title)}</a>
              <span class="muted hidden shrink-0 sm:inline">${details}</span>
              <i class="fa-solid fa-chevron-down muted text-[10px] transition group-open:rotate-180"></i>
            </summary>
            <div class="border-t border-slate-100 px-3 py-2 dark:border-slate-800">
              <p class="muted mb-1 sm:hidden">${details}</p>
              <p class="whitespace-pre-wrap text-slate-600 dark:text-slate-300">${escapeHtml(source.excerpt ?? "")}</p>
              <p class="muted mt-1">Gefunden über: ${escapeHtml(RETRIEVAL[source.retrieval] ?? source.retrieval ?? "–")}</p>
            </div>
          </details>
        </li>`;
      })
      .join("");
    return `<div class="mt-3 border-t border-slate-100 pt-2 dark:border-slate-800">
      <div class="muted mb-1.5 text-xs font-semibold uppercase">Quellen</div>
      <ol class="space-y-1.5 text-xs">${items}</ol>
    </div>`;
  }

  function renderAnalytics(analytics) {
    const isSum = analytics.kind === "sum";
    const sums = Object.entries(analytics.sums ?? {});
    const headline = isSum
      ? sums.length
        ? sums.map(([currency, amount]) => `<span class="text-xl font-semibold">${formatMoney(amount, currency)}</span>`).join('<span class="muted mx-1">+</span>')
        : '<span class="text-lg font-semibold">keine Beträge gefunden</span>'
      : `<span class="text-xl font-semibold">${formatNumber(analytics.count)}</span><span class="muted ml-1">${analytics.count === 1 ? "Dokument" : "Dokumente"}</span>`;
    const filters = (analytics.appliedFilters ?? []).map((filter) => `<span class="badge badge-gray">${escapeHtml(filter)}</span>`).join(" ");
    const rows = (analytics.documents ?? [])
      .map(
        (row) => `<tr>
          <td class="whitespace-nowrap">${row.documentDate ? formatDate(row.documentDate) : "–"}</td>
          <td class="max-w-64 truncate"><a class="text-brand-700 hover:underline dark:text-brand-300" href="/Documents/${encodeURIComponent(row.documentId)}">${escapeHtml(row.title)}</a></td>
          <td class="muted max-w-40 truncate">${escapeHtml(row.correspondent ?? "")}</td>
          <td class="text-right whitespace-nowrap">${row.amount == null ? '<span class="muted">–</span>' : formatMoney(row.amount, row.currency ?? "EUR")}</td>
        </tr>`,
      )
      .join("");
    const notes = [];
    if (isSum) notes.push(`${formatNumber(analytics.count)} ${analytics.count === 1 ? "Dokument" : "Dokumente"} berücksichtigt`);
    if (analytics.withoutAmount) notes.push(`${formatNumber(analytics.withoutAmount)} ohne erkannten Betrag (nicht in der Summe)`);
    if (analytics.truncated) notes.push(`Liste gekürzt auf ${formatNumber(analytics.documents?.length ?? 0)} Einträge`);
    return `<div class="mb-3 rounded-xl border border-brand-200 bg-brand-50/60 p-3 dark:border-brand-900 dark:bg-brand-900/20">
      <div class="mb-1 flex items-center gap-2 text-xs font-semibold tracking-wide text-brand-700 uppercase dark:text-brand-300"><i class="fa-solid fa-calculator"></i>Auswertung aus der Datenbank</div>
      <div class="flex flex-wrap items-baseline gap-1">${headline}</div>
      ${filters ? `<div class="mt-2 flex flex-wrap gap-1 text-xs">${filters}</div>` : ""}
      ${notes.length ? `<p class="muted mt-1 text-xs">${notes.map(escapeHtml).join(" · ")}</p>` : ""}
      ${
        rows
          ? `<details class="mt-2"><summary class="cursor-pointer text-xs font-medium text-brand-700 dark:text-brand-300">Einzelne Dokumente anzeigen</summary>
              <div class="mt-2 max-h-72 overflow-auto rounded-lg bg-white dark:bg-slate-900"><table class="table text-xs"><thead><tr><th>Datum</th><th>Dokument</th><th>Absender</th><th class="text-right">Betrag</th></tr></thead><tbody>${rows}</tbody></table></div>
            </details>`
          : ""
      }
    </div>`;
  }

  // ----------------------------------------------------------------------------------------------
  // Markdown (bewusst kleine, sichere Teilmenge: erst escapen, dann formatieren – keine Links/HTML)
  // ----------------------------------------------------------------------------------------------

  function stripCitations(text) {
    return text.replace(/\s?\[(\d+(?:\s*,\s*\d+)*)\]/g, "");
  }

  function inline(text, sources) {
    const byNumber = new Map(sources.map((source) => [source.number, source]));
    let html = escapeHtml(text);
    html = html.replace(/`([^`\n]+)`/g, "<code>$1</code>");
    html = html.replace(/\*\*([^*\n]+)\*\*/g, "<strong>$1</strong>");
    html = html.replace(/(^|[\s(])\*([^*\n]+)\*(?=[\s).,;:!?]|$)/g, "$1<em>$2</em>");
    html = html.replace(/\[(\d+(?:\s*,\s*\d+)*)\]/g, (match, list) =>
      list
        .split(",")
        .map((value) => {
          const number = Number(value.trim());
          const source = byNumber.get(number);
          if (!source) return `<span class="cite opacity-60" title="Quelle nicht gefunden">${number}</span>`;
          const title = `${source.title}${source.page ? ` · Seite ${source.page}` : ""}`;
          return `<a class="cite" href="${sourceUrl(source)}" title="${escapeHtml(title)}">${number}</a>`;
        })
        .join(""),
    );
    return html;
  }

  function renderMarkdown(text, sources) {
    const lines = text.replace(/\r\n?/g, "\n").split("\n");
    const out = [];
    let paragraph = [];
    let list = null;
    let table = null;
    let code = null;

    const flushParagraph = () => {
      if (paragraph.length) out.push(`<p>${paragraph.map((line) => inline(line, sources)).join("<br>")}</p>`);
      paragraph = [];
    };
    const flushList = () => {
      if (list) out.push(`<${list.type}>${list.items.map((item) => `<li>${inline(item, sources)}</li>`).join("")}</${list.type}>`);
      list = null;
    };
    const flushTable = () => {
      if (!table) return;
      const cells = (row) => row.replace(/^\||\|$/g, "").split("|").map((cell) => cell.trim());
      const [head, ...body] = table.filter((row) => !/^\|?\s*:?-{2,}/.test(row));
      out.push(
        `<div class="my-2 overflow-x-auto"><table class="table text-xs"><thead><tr>${cells(head)
          .map((cell) => `<th>${inline(cell, sources)}</th>`)
          .join("")}</tr></thead><tbody>${body
          .map((row) => `<tr>${cells(row).map((cell) => `<td>${inline(cell, sources)}</td>`).join("")}</tr>`)
          .join("")}</tbody></table></div>`,
      );
      table = null;
    };
    const flushAll = () => {
      flushParagraph();
      flushList();
      flushTable();
    };

    for (const raw of lines) {
      const line = raw.trimEnd();
      if (code) {
        if (/^\s*```/.test(line)) {
          out.push(`<pre class="my-2 overflow-x-auto rounded-lg bg-slate-100 p-3 text-xs dark:bg-slate-800"><code>${escapeHtml(code.join("\n"))}</code></pre>`);
          code = null;
        } else code.push(raw);
        continue;
      }
      if (/^\s*```/.test(line)) {
        flushAll();
        code = [];
        continue;
      }
      if (/^\s*\|.*\|\s*$/.test(line)) {
        flushParagraph();
        flushList();
        (table ??= []).push(line.trim());
        continue;
      }
      flushTable();
      const heading = line.match(/^\s*#{1,6}\s+(.*)$/);
      if (heading) {
        flushAll();
        out.push(`<p class="mt-3 mb-1 font-semibold">${inline(heading[1], sources)}</p>`);
        continue;
      }
      const bullet = line.match(/^\s*[-*•]\s+(.*)$/);
      const numbered = line.match(/^\s*\d+[.)]\s+(.*)$/);
      if (bullet || numbered) {
        flushParagraph();
        const type = bullet ? "ul" : "ol";
        if (list && list.type !== type) flushList();
        (list ??= { type, items: [] }).items.push((bullet ?? numbered)[1]);
        continue;
      }
      if (!line.trim()) {
        flushAll();
        continue;
      }
      if (list && /^\s{2,}\S/.test(raw)) {
        list.items[list.items.length - 1] += ` ${line.trim()}`;
        continue;
      }
      flushList();
      paragraph.push(line.trim());
    }
    if (code) out.push(`<pre class="my-2 overflow-x-auto rounded-lg bg-slate-100 p-3 text-xs dark:bg-slate-800"><code>${escapeHtml(code.join("\n"))}</code></pre>`);
    flushAll();
    return out.join("");
  }

  // ----------------------------------------------------------------------------------------------
  // Fragen stellen (NDJSON-Strom)
  // ----------------------------------------------------------------------------------------------

  function setRunning(running) {
    send.hidden = running;
    stop.hidden = !running;
    input.readOnly = running;
    for (const example of $$("[data-example]", root)) example.disabled = running;
  }

  async function ask(question) {
    question = question.trim();
    if (!question || controller) return;
    const history = messages
      .filter((message) => message.content && !message.error)
      .slice(-8)
      .map((message) => ({ role: message.role, content: message.role === "assistant" ? stripCitations(message.content).slice(0, 4000) : message.content }));

    const userMessage = { role: "user", content: question };
    messages.push(userMessage);
    renderUser(userMessage);
    const answer = { role: "assistant", content: "", sources: [], notices: [] };
    messages.push(answer);
    const bubble = renderAssistant(answer);
    updateAssistant(bubble, answer, { streaming: true });
    updateEmpty();
    stickToBottom = true;
    scrollToBottom(true);
    input.value = "";
    autosize();
    setRunning(true);

    controller = new AbortController();
    let frame = 0;
    const schedule = () => {
      if (frame) return;
      frame = requestAnimationFrame(() => {
        frame = 0;
        updateAssistant(bubble, answer, { streaming: true });
        scrollToBottom();
      });
    };

    try {
      const response = await fetch("/api/assistant/ask", {
        method: "POST",
        headers: { "Content-Type": "application/json", Accept: "application/x-ndjson", RequestVerificationToken: csrfToken() },
        body: JSON.stringify({ question, history, documentIds: scope.length ? scope : null }),
        signal: controller.signal,
        credentials: "same-origin",
      });
      if (response.status === 401) throw new Error("Die Sitzung ist abgelaufen. Bitte neu anmelden.");
      if (!response.ok || !response.body) throw new Error(`Der Assistent ist nicht erreichbar (HTTP ${response.status}).`);

      const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
      let buffer = "";
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        buffer += value;
        let newline;
        while ((newline = buffer.indexOf("\n")) >= 0) {
          const line = buffer.slice(0, newline).trim();
          buffer = buffer.slice(newline + 1);
          if (line) handleEvent(answer, JSON.parse(line));
        }
        schedule();
      }
      if (buffer.trim()) handleEvent(answer, JSON.parse(buffer));
    } catch (error) {
      if (error.name === "AbortError") answer.aborted = true;
      else answer.error = error.message || "Unbekannter Fehler.";
    } finally {
      if (frame) cancelAnimationFrame(frame);
      controller = null;
      setRunning(false);
      if (!answer.content && !answer.error && !answer.aborted && !answer.analytics && !answer.sources?.length) answer.error = "Keine Antwort erhalten.";
      updateAssistant(bubble, answer);
      persist();
      scrollToBottom();
      input.focus();
    }
  }

  function handleEvent(answer, event) {
    switch (event.type) {
      case "sources":
        answer.sources = event.sources ?? [];
        break;
      case "analytics":
        answer.analytics = event.analytics;
        break;
      case "delta":
        answer.content += event.text ?? "";
        break;
      case "notice":
        if (event.text) answer.notices.push(event.text);
        break;
      case "error":
        answer.error = event.text ?? "Fehler bei der Beantwortung.";
        break;
      case "done":
        answer.meta = { model: event.model, durationMs: event.durationMs, promptTokens: event.promptTokens, evalTokens: event.evalTokens };
        break;
    }
  }

  // ----------------------------------------------------------------------------------------------
  // Eingabe
  // ----------------------------------------------------------------------------------------------

  function autosize() {
    input.style.height = "auto";
    input.style.height = `${Math.min(input.scrollHeight + 2, 192)}px`;
  }

  input.addEventListener("input", autosize);
  input.addEventListener("keydown", (event) => {
    if (event.key === "Enter" && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      form.requestSubmit();
    }
  });
  form.addEventListener("submit", (event) => {
    event.preventDefault();
    ask(input.value);
  });
  stop.addEventListener("click", () => controller?.abort());
  root.addEventListener("click", (event) => {
    const example = event.target.closest?.("[data-example]");
    if (example) ask(example.dataset.example);
  });

  $("[data-chat-clear]", root)?.addEventListener("click", async () => {
    if (!messages.length) {
      input.focus();
      return;
    }
    const ok = await dialogs.confirm({ title: "Neues Gespräch", message: "Der bisherige Gesprächsverlauf in diesem Tab wird gelöscht.", confirmLabel: "Neu beginnen" });
    if (!ok) return;
    controller?.abort();
    messages = [];
    persist();
    renderAll();
    input.focus();
  });

  // Esc bricht eine laufende Antwort ab – auch während der Fokus im Eingabefeld steht
  // (der globale Tastenkürzel-Verteiler ignoriert Esc, der Eintrag dient nur der Hilfeübersicht).
  registerShortcut("Escape", "Laufende Antwort abbrechen", () => controller?.abort(), { group: "Assistent" });
  document.addEventListener("keydown", (event) => {
    if (event.key !== "Escape" || !controller || document.querySelector("dialog[open]")) return;
    event.preventDefault();
    controller.abort();
  });
  registerShortcut("i", "Frage eingeben (Eingabefeld fokussieren)", () => input.focus(), { group: "Assistent" });

  // ----------------------------------------------------------------------------------------------
  // Start
  // ----------------------------------------------------------------------------------------------

  restore();
  renderAll();
  autosize();

  const initial = root.dataset.question?.trim();
  if (initial) {
    // Frage aus der Adresse (z. B. „Frage zu diesem Dokument“) nur einmal stellen.
    const url = new URL(location.href);
    url.searchParams.delete("q");
    history.replaceState(history.state, "", url.pathname + url.search + url.hash);
    const last = [...messages].reverse().find((message) => message.role === "user");
    if (last?.content !== initial) ask(initial);
  } else {
    input.focus();
  }
}
