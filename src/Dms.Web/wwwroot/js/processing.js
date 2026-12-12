// Verarbeitung & Monitoring: Live-Status und Live-Protokoll per Server-Sent Events (mit Wiederverbindung und
// Abfrage-Rückfall), Jobliste mit Filtern, Steuerung der Warteschlange.
import {
  $,
  $$,
  api,
  apiPost,
  ApiError,
  copyText,
  debounce,
  dialogs,
  escapeHtml,
  formatBytes,
  formatDateTime,
  formatDuration,
  formatNumber,
  formatRelative,
  formatTime,
  readJsonScript,
  registerShortcut,
  setBusy,
  toast,
  toastError,
} from "./core.js";

const root = $("[data-processing]");
if (root) init(root);

function init(root) {
  const isAdmin = root.dataset.admin === "1";
  const isEditor = root.dataset.editor === "1";
  // Das Protokoll ist Rollen mit Schreibrechten vorbehalten (Server prüft ebenfalls).
  const canLogs = isEditor;
  const decimal = (value, digits = 1) => Number(value ?? 0).toLocaleString("de-DE", { maximumFractionDigits: digits });
  const percentText = (value) => `${decimal(value, 0)} %`;
  const LANE_ICONS = { Io: "fa-file-import", Ocr: "fa-file-lines", Ai: "fa-robot" };
  const LANE_ICON_BY_LABEL = { "Import & Dateien": "fa-file-import", "Text & OCR": "fa-file-lines", "KI & Embeddings": "fa-robot" };

  let status = readJsonScript("monitor-initial", null);
  let lastStatusAt = Date.now();

  // ----------------------------------------------------------------------------------------------
  // Status-Darstellung
  // ----------------------------------------------------------------------------------------------

  const bind = (name, text) => {
    for (const element of $$(`[data-bind="${name}"]`, root)) element.textContent = text;
  };

  function meter(label, percent, detail, { title = "" } = {}) {
    const value = Math.max(0, Math.min(100, Number(percent) || 0));
    const color = value >= 90 ? "bg-rose-500" : value >= 75 ? "bg-amber-500" : "";
    return `<div title="${escapeHtml(title)}">
      <div class="flex items-baseline justify-between gap-2 text-xs"><span class="font-medium">${escapeHtml(label)}</span><span class="muted truncate">${escapeHtml(detail)}</span></div>
      <div class="progress mt-1 h-1.5"><span class="${color}" style="width:${value}%"></span></div>
    </div>`;
  }

  function applyStatus(next) {
    if (!next || typeof next !== "object" || !next.documents) return;
    status = next;
    lastStatusAt = Date.now();
    render();
    maybeRefreshJobs();
  }

  function render() {
    if (!status) return;
    const documents = status.documents ?? {};
    const ai = status.ai ?? {};
    const workers = status.workers ?? [];
    const online = workers.filter((worker) => worker.online);

    // Hinweise
    $("[data-paused-alert]", root).hidden = !status.paused;
    $("[data-worker-alert]", root).hidden = online.length > 0;
    const aiAlert = $("[data-ai-alert]", root);
    let aiProblem = "";
    if (ai.enabled && !ai.ollamaAvailable)
      aiProblem = `Ollama ist unter ${ai.baseUrl} nicht erreichbar${ai.ollamaError ? ` (${ai.ollamaError})` : ""}. Import, OCR und Volltextsuche laufen weiter – KI-Analyse und semantische Suche werden nachgeholt, sobald Ollama wieder erreichbar ist.`;
    else if (ai.enabled && ai.problem) aiProblem = ai.problem;
    aiAlert.hidden = !aiProblem;
    $("[data-ai-alert-text]", aiAlert).textContent = aiProblem;

    // Steuerung
    const toggle = $("[data-queue-toggle]", root);
    if (toggle && toggle.dataset.busy !== "1") {
      toggle.innerHTML = status.paused ? '<i class="fa-solid fa-play"></i><span>Fortsetzen</span>' : '<i class="fa-solid fa-pause"></i><span>Pausieren</span>';
      toggle.classList.toggle("btn-primary", !!status.paused);
      toggle.classList.toggle("btn-secondary", !status.paused);
      toggle.title = status.paused ? "Verarbeitung fortsetzen" : "Verarbeitung pausieren (laufende Jobs werden noch beendet)";
    }
    const retry = $("[data-retry-failed]", root);
    if (retry && retry.dataset.busy !== "1") retry.hidden = !status.failed;

    // Kennzahlen
    const total = documents.total ?? 0;
    const finished = (documents.completed ?? 0) + (documents.failed ?? 0);
    const percent = total ? (finished >= total ? 100 : Math.floor((finished / total) * 100)) : 0;
    bind("progressPercent", total ? percentText(percent) : "–");
    const bar = $('[data-bar="progress"]', root);
    bar.style.width = `${total ? percent : 0}%`;
    bar.parentElement.setAttribute("aria-valuenow", String(percent));
    const inIntake = (documents.pending ?? 0) + (documents.processing ?? 0);
    const progressParts = total ? [`${formatNumber(finished)} von ${formatNumber(total)} Dokumenten fertig`] : ["Noch keine Dokumente"];
    if (inIntake) progressParts.push(`${formatNumber(inIntake)} in Texterkennung`);
    if (documents.searchable) progressParts.push(`${formatNumber(documents.searchable)} warten auf KI`);
    bind("progressText", progressParts.join(" · "));

    bind("pending", formatNumber(status.pending));
    bind("running", formatNumber(status.running));
    bind("failed", formatNumber(status.failed));
    const perMinute = (status.lanes ?? []).reduce((sum, lane) => sum + (lane.perMinute ?? 0), 0);
    bind("perMinute", decimal(perMinute));
    bind("completedHour", formatNumber(status.completedLastHour));
    bind("failedHour", formatNumber(status.failedLastHour));

    let eta = "–";
    let etaHint = "auf Basis der letzten 15 Minuten";
    if (!status.pending && !status.running) etaHint = "Warteschlange ist leer";
    else if (status.paused) {
      eta = "pausiert";
      etaHint = "Verarbeitung ist angehalten";
    } else if (!online.length) {
      eta = "gestoppt";
      etaHint = "kein Worker aktiv";
    } else if (status.etaSeconds == null) {
      eta = "wird ermittelt";
      etaHint = "noch zu wenige Messwerte";
    } else if (status.etaSeconds > 0) eta = `≈ ${formatDuration(status.etaSeconds * 1000)}`;
    bind("eta", eta);
    bind("etaHint", etaHint);

    bind("documentsTotal", total ? `${formatNumber(total)} Dokumente · ${formatNumber(documents.needsReview)} zu prüfen · ${formatNumber(documents.trash)} im Papierkorb` : "");
    renderPipeline(documents, ai);
    renderRunning(status.runningJobs ?? []);
    renderLanes(status.lanes ?? []);
    renderSystem(workers);
    renderAi(ai, documents);
  }

  function renderPipeline(documents, ai) {
    const total = documents.total ?? 0;
    const step = ({ icon, title, done, open, failed, note, disabled, link }) => {
      const value = total ? Math.round((done / total) * 100) : 0;
      const details = disabled
        ? `<span class="muted">${escapeHtml(disabled)}</span>`
        : [
            `${formatNumber(done)} von ${formatNumber(total)}`,
            open ? `${formatNumber(open)} ausstehend` : null,
            failed ? `<span class="text-rose-600 dark:text-rose-400">${formatNumber(failed)} fehlgeschlagen</span>` : null,
          ]
            .filter(Boolean)
            .join(" · ");
      return `<div class="${disabled ? "opacity-70" : ""}">
        <div class="flex items-center gap-2 text-sm font-medium"><i class="fa-solid ${icon} muted w-4 text-center"></i>${escapeHtml(title)}<span class="ml-auto tabular-nums">${disabled || !total ? "" : percentText(value)}</span></div>
        <div class="progress mt-2"><span class="${disabled ? "bg-slate-400" : ""}" style="width:${disabled ? 0 : value}%"></span></div>
        <div class="muted mt-1.5 text-xs">${details}</div>
        ${note ? `<div class="muted mt-1 text-xs">${note}</div>` : ""}
        ${link ?? ""}
      </div>`;
    };
    const textDone = (documents.searchable ?? 0) + (documents.completed ?? 0);
    const embedding = documents.embeddingModel ?? ai.embeddingModel;
    $("[data-pipeline]", root).innerHTML = [
      step({
        icon: "fa-file-lines",
        title: "Text & OCR",
        done: textDone,
        open: (documents.pending ?? 0) + (documents.processing ?? 0),
        failed: documents.failed,
        note: documents.ocrPending ? `${formatNumber(documents.ocrPending)} Dokumente warten auf OCR` : "Text wird eingebettet gelesen oder per OCR erkannt.",
      }),
      step({
        icon: "fa-robot",
        title: "KI-Analyse",
        done: documents.aiDone ?? 0,
        open: documents.aiPending,
        failed: documents.aiFailed,
        disabled: ai.enabled ? null : "KI-Funktionen sind deaktiviert",
        note: ai.enabled ? `Titel, Typ, Absender, Datum, Beträge und Tags${ai.textModel ? ` · Modell ${escapeHtml(ai.textModel)}` : ""}` : null,
      }),
      step({
        icon: "fa-diagram-project",
        title: "Semantische Suche",
        done: documents.embeddedDocuments ?? 0,
        disabled: !ai.enabled ? "KI-Funktionen sind deaktiviert" : !embedding ? "Kein Embedding-Modell eingerichtet" : null,
        note: embedding ? `Bedeutungssuche mit ${escapeHtml(embedding)}` : null,
        link: ai.enabled && !embedding && isAdmin ? '<a class="mt-1 inline-block text-xs text-brand-700 hover:underline dark:text-brand-300" href="/Settings/Models">Embedding-Modell einrichten</a>' : "",
      }),
    ].join("");
  }

  function renderRunning(jobs) {
    bind("runningCount", jobs.length ? `${formatNumber(jobs.length)} aktiv` : "");
    const list = $("[data-running]", root);
    if (!jobs.length) {
      list.innerHTML = `<li class="muted px-4 py-6 text-center text-sm">${
        status.paused ? '<i class="fa-solid fa-circle-pause mr-1"></i>Verarbeitung pausiert.' : status.pending ? "Warte auf freien Worker …" : '<i class="fa-solid fa-mug-hot mr-1"></i>Keine laufenden Jobs – alles erledigt.'
      }</li>`;
      return;
    }
    list.innerHTML = jobs
      .map((job) => {
        const icon = LANE_ICON_BY_LABEL[job.lane] ?? "fa-gear";
        const title = job.title
          ? job.documentId
            ? `<a class="min-w-0 truncate text-brand-700 hover:underline dark:text-brand-300" href="/Documents/${encodeURIComponent(job.documentId)}">${escapeHtml(job.title)}</a>`
            : `<span class="min-w-0 truncate">${escapeHtml(job.title)}</span>`
          : "";
        const percent = job.percent == null ? null : Math.max(0, Math.min(100, job.percent));
        return `<li class="flex items-start gap-3 px-4 py-3" title="${escapeHtml(job.worker ? `Worker: ${job.worker}` : "")}">
          <span class="mt-0.5 flex size-8 shrink-0 items-center justify-center rounded-lg bg-sky-50 text-sky-600 dark:bg-sky-900/40 dark:text-sky-300"><i class="fa-solid ${icon}"></i></span>
          <div class="min-w-0 flex-1">
            <div class="flex min-w-0 items-baseline gap-2"><span class="shrink-0 font-medium">${escapeHtml(job.type)}</span>${title}</div>
            <div class="muted text-xs">${escapeHtml(job.progress || "läuft …")}${percent == null ? "" : ` · ${percentText(percent)}`} · seit <span data-since="${escapeHtml(job.startedAt ?? "")}">${job.startedAt ? formatDuration(Date.now() - Date.parse(job.startedAt)) : "–"}</span></div>
            ${percent == null ? "" : `<div class="progress mt-1.5 h-1.5"><span style="width:${percent}%"></span></div>`}
          </div>
          <div class="flex shrink-0 items-center">
            ${canLogs ? `<button type="button" class="btn-icon size-8" data-job-log="${job.id}" title="Protokoll dieses Jobs" aria-label="Protokoll dieses Jobs"><i class="fa-solid fa-terminal text-xs"></i></button>` : ""}
            ${isEditor ? `<button type="button" class="btn-icon size-8" data-cancel-job="${job.id}" data-running="1" title="Job abbrechen" aria-label="Job abbrechen"><i class="fa-solid fa-stop text-xs"></i></button>` : ""}
          </div>
        </li>`;
      })
      .join("");
  }

  function renderLanes(lanes) {
    $("[data-lanes]", root).innerHTML = lanes
      .map((lane) => {
        const eta = lane.etaSeconds === 0 ? "–" : lane.etaSeconds == null ? '<span class="muted" title="Noch keine Messwerte aus den letzten 15 Minuten">?</span>' : formatDuration(lane.etaSeconds * 1000);
        const action = isAdmin
          ? `<td class="text-right">${
              lane.pending
                ? `<button type="button" class="btn btn-ghost btn-sm" data-cancel-lane="${escapeHtml(lane.key)}" data-lane-label="${escapeHtml(lane.lane)}" data-lane-count="${lane.pending}" title="Alle wartenden Jobs dieser Spur abbrechen"><i class="fa-solid fa-ban"></i><span class="hidden lg:inline">Wartende abbrechen</span></button>`
                : ""
            }</td>`
          : "";
        return `<tr>
          <td class="whitespace-nowrap"><i class="fa-solid ${LANE_ICONS[lane.key] ?? "fa-gear"} muted mr-1.5 w-4 text-center"></i>${escapeHtml(lane.lane)}</td>
          <td class="text-right tabular-nums">${formatNumber(lane.pending)}</td>
          <td class="text-right tabular-nums">${lane.running ? `<span class="text-sky-600 dark:text-sky-400">${formatNumber(lane.running)}</span>` : "0"}</td>
          <td class="text-right tabular-nums ${lane.failed ? "text-rose-600 dark:text-rose-400" : ""}">${formatNumber(lane.failed)}</td>
          <td class="text-right tabular-nums">${decimal(lane.perMinute)}</td>
          <td class="text-right whitespace-nowrap">${lane.avgDurationMs == null ? "–" : formatDuration(lane.avgDurationMs)}</td>
          <td class="text-right whitespace-nowrap">${eta}</td>
          ${action}
        </tr>`;
      })
      .join("");
  }

  function renderSystem(workers) {
    const container = $("[data-system]", root);
    const online = workers.filter((worker) => worker.online);
    bind("workerSummary", online.length ? `${online.length} Worker aktiv` : workers.length ? "Worker offline" : "");
    if (!workers.length) {
      container.innerHTML = '<p class="muted">Bisher hat sich kein Worker gemeldet. Ressourcenwerte erscheinen, sobald der Worker-Container läuft.</p>';
      return;
    }
    container.innerHTML = workers
      .slice(0, 3)
      .map((worker) => {
        const m = worker.metrics ?? {};
        const caps = worker.capabilities ?? {};
        const parts = [];
        if (m.cpuPercent != null) {
          const load = Array.isArray(m.loadAverage) && m.loadAverage.length ? ` · Last ${m.loadAverage.map((value) => decimal(value, 2)).join(" / ")}` : "";
          parts.push(meter("CPU", m.cpuPercent, `${percentText(m.cpuPercent)} von ${m.cpuCount ?? "?"} Kernen${load}`));
        }
        const limit = m.containerMemoryLimitBytes;
        if (limit && m.containerMemoryBytes != null && (!m.memoryTotalBytes || limit < m.memoryTotalBytes)) {
          parts.push(meter("Arbeitsspeicher (Container)", (m.containerMemoryBytes / limit) * 100, `${formatBytes(m.containerMemoryBytes)} von ${formatBytes(limit)}`));
        } else if (m.memoryTotalBytes) {
          const used = m.memoryTotalBytes - (m.memoryAvailableBytes ?? 0);
          parts.push(meter("Arbeitsspeicher", (used / m.memoryTotalBytes) * 100, `${formatBytes(used)} von ${formatBytes(m.memoryTotalBytes)}`));
        }
        for (const disk of m.disks ?? []) {
          const used = disk.usedPercent ?? (disk.totalBytes ? ((disk.totalBytes - disk.freeBytes) / disk.totalBytes) * 100 : 0);
          parts.push(meter(`Speicher: ${disk.name}`, used, `${formatBytes(disk.freeBytes)} frei von ${formatBytes(disk.totalBytes)}`, { title: disk.path }));
        }
        for (const gpu of m.gpus ?? []) {
          const vram = gpu.memoryTotalMb ? (gpu.memoryUsedMb / gpu.memoryTotalMb) * 100 : 0;
          const detail = [gpu.utilizationPercent != null ? `${gpu.utilizationPercent} % Last` : null, gpu.memoryTotalMb ? `${formatBytes(gpu.memoryUsedMb * 1048576)} / ${formatBytes(gpu.memoryTotalMb * 1048576)} VRAM` : null, gpu.temperatureC != null ? `${gpu.temperatureC} °C` : null]
            .filter(Boolean)
            .join(" · ");
          parts.push(meter(`GPU: ${gpu.name}`, vram, detail));
        }
        if (!(m.gpus ?? []).length && m.gpuNote) parts.push(`<p class="muted text-xs"><i class="fa-solid fa-microchip mr-1"></i>${escapeHtml(m.gpuNote)}</p>`);
        const models = m.ollamaModels ?? [];
        if (models.length)
          parts.push(`<div class="text-xs"><div class="font-medium">Geladene KI-Modelle</div><ul class="muted mt-0.5 space-y-0.5">${models
            .map((model) => `<li class="flex justify-between gap-2"><span class="truncate">${escapeHtml(model.name)}</span><span class="shrink-0">${model.sizeVram ? `${formatBytes(model.sizeVram)} VRAM` : `${formatBytes(model.sizeBytes)} RAM`}</span></li>`)
            .join("")}</ul></div>`);
        const tool = (label, value, hint) => {
          const ok = value !== null && value !== undefined && value !== false;
          return `<span class="badge ${ok ? "badge-green" : "badge-gray"}" title="${escapeHtml(hint ?? (typeof value === "string" ? value : ""))}"><i class="fa-solid ${ok ? "fa-check" : "fa-xmark"}"></i>${escapeHtml(label)}</span>`;
        };
        const languages = Array.isArray(caps.tesseractLanguages) ? caps.tesseractLanguages.filter((lang) => lang !== "osd") : [];
        parts.push(`<div class="flex flex-wrap gap-1">${[
          tool("OCRmyPDF", caps.ocrMyPdf),
          tool(`Tesseract${languages.length ? ` (${languages.slice(0, 4).join(", ")}${languages.length > 4 ? " …" : ""})` : ""}`, caps.tesseract, languages.length ? `Sprachen: ${languages.join(", ")}` : undefined),
          tool("LibreOffice", caps.libreOffice),
          tool("Poppler", caps.pdftoppm || null),
          tool("Drehungserkennung", caps.osd || null, "Tesseract-OSD für automatisches Drehen gescannter Seiten"),
        ].join("")}</div>`);
        return `<div class="space-y-3 ${worker.online ? "" : "opacity-60"}">
          <div class="flex items-center gap-2">
            <span class="size-2 shrink-0 rounded-full ${worker.online ? "bg-emerald-500" : "bg-rose-500"}"></span>
            <span class="truncate font-medium" title="${escapeHtml(worker.workerId)}">${escapeHtml(worker.hostName)}</span>
            <span class="muted text-xs">${escapeHtml(worker.version ?? "")}</span>
            <span class="muted ml-auto shrink-0 text-xs">${worker.online ? `läuft seit ${formatDuration(Date.now() - Date.parse(worker.startedAt))}` : `zuletzt ${formatRelative(worker.heartbeatAt)}`}</span>
          </div>
          ${parts.join("")}
        </div>`;
      })
      .join('<hr class="border-slate-100 dark:border-slate-800">');
  }

  function renderAi(ai, documents) {
    const badge = $('[data-bind-badge="ollama"]', root);
    badge.innerHTML = !ai.enabled
      ? '<span class="badge badge-gray">deaktiviert</span>'
      : ai.ollamaAvailable
        ? `<span class="badge badge-green"><i class="fa-solid fa-circle-check"></i>verbunden${ai.ollamaVersion ? ` · ${escapeHtml(ai.ollamaVersion)}` : ""}</span>`
        : '<span class="badge badge-red"><i class="fa-solid fa-plug-circle-xmark"></i>nicht erreichbar</span>';
    const row = (label, value, hint) =>
      `<div class="flex items-baseline justify-between gap-3"><dt class="muted shrink-0">${label}</dt><dd class="min-w-0 truncate text-right" title="${escapeHtml(hint ?? value ?? "")}">${value ? escapeHtml(value) : '<span class="muted">–</span>'}</dd></div>`;
    const warnings = [ai.enabled && ai.ollamaAvailable ? ai.problem : null, ai.enabled ? ai.embeddingProblem : null]
      .filter(Boolean)
      .map((text) => `<p class="text-xs text-amber-700 dark:text-amber-300"><i class="fa-solid fa-triangle-exclamation mr-1"></i>${escapeHtml(text)}</p>`)
      .join("");
    const links = isAdmin
      ? `<div class="flex flex-wrap gap-2 pt-1"><a class="btn btn-secondary btn-sm" href="/Settings/Models"><i class="fa-solid fa-cubes"></i>Modelle</a><a class="btn btn-ghost btn-sm" href="/Settings#sec-ai"><i class="fa-solid fa-sliders"></i>KI-Einstellungen</a></div>`
      : "";
    $("[data-ai]", root).innerHTML = `<dl class="space-y-1.5">
        ${row("Server", ai.baseUrl)}
        ${row("Textmodell", ai.textModel)}
        ${row("Bildmodell", ai.visionModel, ai.visionModel ? undefined : "Kein Bildmodell – Fotos und Scans ohne Text werden nur per OCR gelesen")}
        ${row("Embedding-Modell", ai.embeddingModel)}
        ${row("Semantisch erschlossen", `${formatNumber(documents.embeddedDocuments ?? 0)} von ${formatNumber(documents.total ?? 0)} Dokumenten`)}
      </dl>${warnings}${links}`;
  }

  // ----------------------------------------------------------------------------------------------
  // Jobliste
  // ----------------------------------------------------------------------------------------------

  const JOB_BADGES = {
    Pending: ["badge-gray", "fa-clock"],
    Running: ["badge-blue", "fa-spinner fa-spin"],
    Succeeded: ["badge-green", "fa-check"],
    Failed: ["badge-red", "fa-xmark"],
    Cancelled: ["badge-gray", "fa-ban"],
  };
  const jobs = { status: "", lane: "", page: 1, loading: false, loadedAt: 0, signature: "", timer: null };
  const jobsBody = $("[data-jobs]", root);
  const jobsPager = $("[data-jobs-pager]", root);

  async function loadJobs() {
    if (jobs.loading) return;
    jobs.loading = true;
    clearTimeout(jobs.timer);
    const params = new URLSearchParams();
    if (jobs.status) params.set("status", jobs.status);
    if (jobs.lane) params.set("lane", jobs.lane);
    if (jobs.page > 1) params.set("page", String(jobs.page));
    try {
      const data = await api(`/api/jobs?${params}`);
      jobs.loadedAt = Date.now();
      renderJobs(data);
    } catch (error) {
      jobsBody.innerHTML = `<tr><td colspan="7" class="p-6 text-center text-rose-600">${escapeHtml(error.message)}</td></tr>`;
      jobsPager.innerHTML = "";
    } finally {
      jobs.loading = false;
    }
  }

  function renderJobs(data) {
    const items = data.items ?? [];
    if (!items.length) {
      jobsBody.innerHTML = `<tr><td colspan="7" class="muted p-6 text-center">Keine Jobs${jobs.status || jobs.lane ? " für diese Auswahl" : ""}.</td></tr>`;
    } else {
      const now = Date.now();
      jobsBody.innerHTML = items
        .map((job) => {
          const [badgeClass, badgeIcon] = JOB_BADGES[job.status] ?? ["badge-gray", "fa-circle"];
          const title = job.title
            ? job.documentId
              ? `<a class="block max-w-md truncate text-xs text-brand-700 hover:underline dark:text-brand-300" href="/Documents/${encodeURIComponent(job.documentId)}">${escapeHtml(job.title)}</a>`
              : `<span class="muted block max-w-md truncate text-xs">${escapeHtml(job.title)}</span>`
            : "";
          let detail = "";
          if (job.status === "Failed" && job.lastError)
            detail = `<div class="mt-1 line-clamp-2 max-w-xl text-xs text-rose-600 dark:text-rose-400" title="${escapeHtml(job.lastError)}">${escapeHtml(job.lastError)}</div>`;
          else if (job.status === "Running" && job.progressMessage)
            detail = `<div class="muted mt-0.5 text-xs">${escapeHtml(job.progressMessage)}${job.progressPercent == null ? "" : ` · ${percentText(job.progressPercent)}`}</div>`;
          else if (job.status === "Pending" && job.availableAt && Date.parse(job.availableAt) > now + 5000)
            detail = `<div class="muted mt-0.5 text-xs">${job.attempts ? "Nächster Versuch" : "Startet"} um ${formatTime(job.availableAt)}${job.lastError ? ` · letzter Fehler: ${escapeHtml(job.lastError.slice(0, 160))}` : ""}</div>`;
          const duration =
            job.durationMs != null
              ? formatDuration(job.durationMs)
              : job.status === "Running" && job.startedAt
                ? `<span data-since="${escapeHtml(job.startedAt)}">${formatDuration(now - Date.parse(job.startedAt))}</span>`
                : "–";
          const actions = canLogs ? [`<button type="button" class="btn-icon size-8" data-job-log="${job.id}" title="Protokoll dieses Jobs" aria-label="Protokoll dieses Jobs"><i class="fa-solid fa-terminal text-xs"></i></button>`] : [];
          if (isEditor && (job.status === "Running" || job.status === "Pending"))
            actions.push(`<button type="button" class="btn-icon size-8" data-cancel-job="${job.id}" data-running="${job.status === "Running" ? 1 : 0}" title="Abbrechen" aria-label="Job abbrechen"><i class="fa-solid fa-stop text-xs"></i></button>`);
          if (isEditor && (job.status === "Failed" || job.status === "Cancelled"))
            actions.push(`<button type="button" class="btn-icon size-8" data-retry-job="${job.id}" title="Erneut versuchen" aria-label="Job erneut versuchen"><i class="fa-solid fa-rotate-right text-xs"></i></button>`);
          return `<tr>
            <td class="muted tabular-nums">${job.id}</td>
            <td class="min-w-0"><div class="flex flex-wrap items-center gap-x-2 gap-y-0.5"><span class="font-medium">${escapeHtml(job.type)}</span><span class="muted text-xs"><i class="fa-solid ${LANE_ICONS[job.laneKey] ?? "fa-gear"} mr-1"></i>${escapeHtml(job.lane)}</span></div>${title}${detail}</td>
            <td><span class="badge ${badgeClass}"><i class="fa-solid ${badgeIcon}"></i>${escapeHtml(job.statusLabel ?? job.status)}</span></td>
            <td class="muted hidden whitespace-nowrap md:table-cell" title="${escapeHtml(formatDateTime(job.createdAt))}">${formatRelative(job.createdAt)}</td>
            <td class="hidden text-right whitespace-nowrap md:table-cell">${duration}</td>
            <td class="text-right tabular-nums ${job.attempts > 1 ? "text-amber-600 dark:text-amber-400" : ""}">${job.attempts}/${job.maxAttempts}</td>
            <td class="text-right whitespace-nowrap">${actions.join("")}</td>
          </tr>`;
        })
        .join("");
    }
    const total = data.total ?? 0;
    const size = data.pageSize ?? 50;
    const page = data.page ?? 1;
    const pages = Math.max(1, Math.ceil(total / size));
    if (page > pages && total > 0) {
      jobs.page = pages;
      loadJobs();
      return;
    }
    const from = total ? (page - 1) * size + 1 : 0;
    const to = Math.min(total, page * size);
    jobsPager.innerHTML = `<span class="muted">${total ? `${formatNumber(from)}–${formatNumber(to)} von ${formatNumber(total)} Jobs` : ""}</span>
      <div class="flex items-center gap-1">
        <button type="button" class="btn btn-ghost btn-sm" data-jobs-page="${page - 1}" ${page <= 1 ? "disabled" : ""}><i class="fa-solid fa-chevron-left"></i>Zurück</button>
        <span class="muted px-1 text-xs">Seite ${formatNumber(page)} / ${formatNumber(pages)}</span>
        <button type="button" class="btn btn-ghost btn-sm" data-jobs-page="${page + 1}" ${page >= pages ? "disabled" : ""}>Weiter<i class="fa-solid fa-chevron-right"></i></button>
      </div>`;
  }

  /** Lädt die Jobliste nach, wenn sich die Warteschlange geändert hat – höchstens alle 4 Sekunden und nur auf Seite 1. */
  function maybeRefreshJobs() {
    if (!status) return;
    const signature = [status.pending, status.running, status.failed, status.completedLastHour, status.failedLastHour, (status.runningJobs ?? []).map((job) => job.id).join(",")].join("|");
    if (signature === jobs.signature) return;
    jobs.signature = signature;
    if (jobs.page !== 1 || document.hidden) return;
    const wait = Math.max(0, 4000 - (Date.now() - jobs.loadedAt));
    clearTimeout(jobs.timer);
    jobs.timer = setTimeout(loadJobs, wait);
  }

  for (const tab of $$("[data-job-status]", root)) {
    tab.addEventListener("click", () => {
      for (const other of $$("[data-job-status]", root)) {
        const active = other === tab;
        other.classList.toggle("active", active);
        other.setAttribute("aria-selected", String(active));
      }
      jobs.status = tab.dataset.jobStatus;
      jobs.page = 1;
      loadJobs();
    });
  }
  $("[data-job-lane]", root).addEventListener("change", (event) => {
    jobs.lane = event.target.value;
    jobs.page = 1;
    loadJobs();
  });
  $("[data-jobs-refresh]", root).addEventListener("click", () => loadJobs());
  jobsPager.addEventListener("click", (event) => {
    const button = event.target.closest("[data-jobs-page]");
    if (!button || button.disabled) return;
    jobs.page = Math.max(1, Number(button.dataset.jobsPage));
    loadJobs().then(() => $("[data-jobs-section]", root).scrollIntoView({ block: "start", behavior: "smooth" }));
  });

  // ----------------------------------------------------------------------------------------------
  // Aktionen
  // ----------------------------------------------------------------------------------------------

  root.addEventListener("click", async (event) => {
    const target = event.target.closest("button, a");
    if (!target || !root.contains(target)) return;

    if (target.matches("[data-job-log]")) {
      setLogFilter({ jobId: target.dataset.jobLog });
      $("#logs").scrollIntoView({ block: "start", behavior: "smooth" });
      return;
    }

    if (target.matches("[data-cancel-job]")) {
      const id = target.dataset.cancelJob;
      const running = target.dataset.running === "1";
      const ok = await dialogs.confirm({
        title: `Job #${id} abbrechen?`,
        message: running
          ? "Der laufende Schritt wird abgebrochen. Das Dokument bleibt im bisherigen Zustand und kann später über „Neu verarbeiten“ erneut angestoßen werden."
          : "Der wartende Job wird aus der Warteschlange genommen.",
        confirmLabel: "Job abbrechen",
        danger: running,
      });
      if (!ok) return;
      try {
        await apiPost(`/api/jobs/${encodeURIComponent(id)}/cancel`);
        toast(`Job #${id} abgebrochen.`, "success");
        loadJobs();
      } catch (error) {
        toastError(error, "Abbrechen fehlgeschlagen");
      }
      return;
    }

    if (target.matches("[data-retry-job]")) {
      const id = target.dataset.retryJob;
      try {
        const result = await apiPost(`/api/jobs/${encodeURIComponent(id)}/retry`);
        toast(result?.count ? `Job #${id} wird erneut ausgeführt.` : `Job #${id} konnte nicht erneut eingereiht werden.`, result?.count ? "success" : "warning");
        loadJobs();
      } catch (error) {
        toastError(error, "Wiederholen fehlgeschlagen");
      }
      return;
    }

    if (target.matches("[data-cancel-lane]")) {
      const label = target.dataset.laneLabel;
      const count = Number(target.dataset.laneCount);
      const ok = await dialogs.confirm({
        title: "Wartende Jobs abbrechen?",
        message: `${formatNumber(count)} wartende Jobs der Spur „${label}“ werden abgebrochen. Betroffene Dokumente bleiben unvollständig verarbeitet und können später über „Neu verarbeiten“ erneut angestoßen werden.`,
        confirmLabel: "Alle abbrechen",
        danger: true,
      });
      if (!ok) return;
      const restore = setBusy(target, "Breche ab …");
      try {
        const result = await apiPost(`/api/jobs/cancel-pending?lane=${encodeURIComponent(target.dataset.cancelLane)}`);
        toast(`${formatNumber(result?.count ?? 0)} Jobs abgebrochen.`, "success");
        loadJobs();
      } catch (error) {
        toastError(error, "Abbrechen fehlgeschlagen");
      } finally {
        restore();
      }
      return;
    }

    if (target.matches("[data-retry-failed]")) {
      const restore = setBusy(target, "Wird eingereiht …");
      try {
        const result = await apiPost("/api/jobs/retry-failed");
        toast(result?.count ? `${formatNumber(result.count)} fehlgeschlagene Jobs werden erneut versucht.` : "Keine fehlgeschlagenen Jobs vorhanden.", result?.count ? "success" : "info");
        loadJobs();
      } catch (error) {
        toastError(error, "Wiederholen fehlgeschlagen");
      } finally {
        restore();
      }
      return;
    }

    if (target.matches("[data-queue-toggle]")) {
      const pause = !status?.paused;
      const restore = setBusy(target, pause ? "Pausiere …" : "Setze fort …");
      try {
        await apiPost(pause ? "/api/jobs/pause" : "/api/jobs/resume");
        if (status) status.paused = pause;
        toast(pause ? "Verarbeitung pausiert – laufende Jobs werden noch beendet." : "Verarbeitung wird fortgesetzt.", "success");
      } catch (error) {
        toastError(error, "Umschalten fehlgeschlagen");
      } finally {
        restore();
        render();
      }
    }
  });

  // ----------------------------------------------------------------------------------------------
  // Live-Protokoll
  // ----------------------------------------------------------------------------------------------

  const terminal = $("[data-terminal]", root);
  const levelSelect = $("[data-log-level]", root);
  const sourceSelect = $("[data-log-source]", root);
  const searchInput = $("[data-log-search]", root);
  const autoscrollButton = $("[data-log-autoscroll]", root);
  const newButton = $("[data-log-new]", root);
  const olderButton = $("[data-log-older]", root);
  const downloadLink = $("[data-log-download]", root);
  const MAX_LINES = 5000;
  const HARD_MAX_LINES = 20000;
  const LEVEL_RANK = { Trace: 0, Debug: 1, Information: 2, Warning: 3, Error: 4, Critical: 5 };
  const LEVEL_MIN = { "": 0, information: 2, warning: 3, error: 4 };
  const LEVEL_SHORT = { Trace: "TRC", Debug: "DBG", Information: "INF", Warning: "WRN", Error: "ERR", Critical: "CRT" };
  const LOG_PREFS = "dms-log-filter";

  const docBadge = $("[data-log-doc]", root);
  const logs = {
    level: levelSelect.value,
    source: "",
    search: "",
    documentId: docBadge?.dataset.logDoc || null,
    documentTitle: docBadge ? docBadge.textContent.trim() : null,
    jobId: root.dataset.jobId || null,
    firstId: null,
    lastId: 0,
    renderedMaxId: 0,
    count: 0,
    autoscroll: true,
    reloading: false,
    buffered: [],
    exhausted: false,
  };
  try {
    const prefs = JSON.parse(localStorage.getItem(LOG_PREFS) ?? "{}");
    if (prefs.level !== undefined && [...levelSelect.options].some((option) => option.value === prefs.level)) logs.level = prefs.level;
    if (prefs.source !== undefined && [...sourceSelect.options].some((option) => option.value === prefs.source)) logs.source = prefs.source;
  } catch {
    // Ungültige gespeicherte Werte ignorieren.
  }
  levelSelect.value = logs.level;
  sourceSelect.value = logs.source;

  // Filter-Chips (Dokument/Job) – ersetzen den serverseitig gerenderten Dokumentfilter, damit sich Filter ohne Neuladen entfernen lassen.
  const chips = document.createElement("span");
  chips.className = "flex flex-wrap items-center gap-1";
  chips.dataset.logChips = "";
  searchInput.after(chips);
  docBadge?.remove();

  function renderChips() {
    const chip = (kind, icon, text, label) =>
      `<span class="badge badge-blue max-w-72"><i class="fa-solid ${icon}"></i><span class="truncate">${escapeHtml(text)}</span><button type="button" class="ml-1 cursor-pointer" data-chip-remove="${kind}" title="${label}" aria-label="${label}"><i class="fa-solid fa-xmark"></i></button></span>`;
    chips.innerHTML = [
      logs.documentId ? chip("doc", "fa-file", logs.documentTitle || "Dokument", "Dokumentfilter entfernen") : "",
      logs.jobId ? chip("job", "fa-gears", `Job #${logs.jobId}`, "Jobfilter entfernen") : "",
    ].join("");
  }

  chips.addEventListener("click", (event) => {
    const button = event.target.closest("[data-chip-remove]");
    if (!button) return;
    setLogFilter(button.dataset.chipRemove === "doc" ? { documentId: null } : { jobId: null });
  });

  function setLogFilter(changes) {
    Object.assign(logs, changes);
    if (changes.documentId === null) logs.documentTitle = null;
    const url = new URL(location.href);
    for (const [key, value] of [
      ["documentId", logs.documentId],
      ["jobId", logs.jobId],
    ]) {
      if (value) url.searchParams.set(key, value);
      else url.searchParams.delete(key);
    }
    history.replaceState(history.state, "", url.pathname + url.search + url.hash);
    renderChips();
    reloadLogs();
  }

  function filterParams() {
    const params = new URLSearchParams();
    if (logs.level) params.set("level", logs.level);
    if (logs.source) params.set("source", logs.source);
    if (logs.search) params.set("q", logs.search);
    if (logs.documentId) params.set("documentId", logs.documentId);
    if (logs.jobId) params.set("jobId", logs.jobId);
    return params;
  }

  const filtered = () => !!(logs.level || logs.source || logs.search || logs.documentId || logs.jobId);

  function matches(line) {
    if ((LEVEL_RANK[line.level] ?? 2) < (LEVEL_MIN[logs.level] ?? 0)) return false;
    if (logs.source === "tool" && !(line.category ?? "").startsWith("tool:")) return false;
    if (logs.source && logs.source !== "tool" && !(line.source ?? "").startsWith(logs.source)) return false;
    if (logs.documentId && line.documentId !== logs.documentId) return false;
    if (logs.jobId && String(line.jobId ?? "") !== String(logs.jobId)) return false;
    if (logs.search) {
      const needle = logs.search.toLowerCase();
      if (!(line.message ?? "").toLowerCase().includes(needle) && !(line.category ?? "").toLowerCase().includes(needle)) return false;
    }
    return true;
  }

  const pad = (value, length = 2) => String(value).padStart(length, "0");

  function lineElement(line) {
    const element = document.createElement("div");
    element.className = "ln";
    element.dataset.id = line.id;
    const date = new Date(line.ts);
    const time = Number.isNaN(date.getTime()) ? "" : `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}.${pad(date.getMilliseconds(), 3)}`;
    const category = line.category ?? "";
    const shortCategory = category.includes(".") ? category.slice(category.lastIndexOf(".") + 1) : category;
    const level = LEVEL_RANK[line.level] === undefined ? "Information" : line.level;
    // Alles in einer Zeile erzeugen: .ln nutzt white-space: pre-wrap, Zeilenumbrüche im Markup wären sichtbar.
    let html =
      `<span class="ts" title="${escapeHtml(formatDateTime(line.ts))}">${time}</span> ` +
      `<span class="lv-${level}">${LEVEL_SHORT[level]}</span> ` +
      `<span class="src">${escapeHtml((line.source ?? "-").padEnd(6))}</span> ` +
      `<span class="cat" title="${escapeHtml(category)}">${escapeHtml(shortCategory)}</span> ` +
      `<span class="msg">${escapeHtml(line.message ?? "")}</span>`;
    if (line.documentId) html += ` <a class="text-sky-400 hover:underline" href="/Documents/${encodeURIComponent(line.documentId)}" title="Dokument öffnen">↗</a>`;
    if (line.jobId) html += ` <button type="button" class="cursor-pointer text-slate-500 hover:text-slate-300" data-job-log="${line.jobId}" title="Nur Job #${line.jobId} anzeigen">#${line.jobId}</button>`;
    if (line.exception)
      html += `<details class="ml-6"><summary class="cursor-pointer text-rose-300">Ausnahme anzeigen</summary><pre class="overflow-x-auto whitespace-pre text-rose-300">${escapeHtml(line.exception)}</pre></details>`;
    element.innerHTML = html;
    return element;
  }

  function nearBottom() {
    return terminal.scrollHeight - terminal.scrollTop - terminal.clientHeight < 24;
  }

  function scrollToEnd() {
    terminal.scrollTop = terminal.scrollHeight;
  }

  function updateLogCount() {
    $("[data-log-count]", root).textContent = logs.count ? `${formatNumber(logs.count)} Zeilen${filtered() ? " · gefiltert" : ""}` : "";
    downloadLink.href = `/api/monitor/logs/download?${filterParams()}`;
  }

  function setAutoscroll(enabled) {
    logs.autoscroll = enabled;
    autoscrollButton.setAttribute("aria-pressed", String(enabled));
    autoscrollButton.classList.toggle("text-brand-600", enabled);
    autoscrollButton.classList.toggle("dark:text-brand-300", enabled);
    if (enabled) {
      newButton.hidden = true;
      scrollToEnd();
    }
  }

  function trimLines() {
    const limit = logs.autoscroll ? MAX_LINES : HARD_MAX_LINES;
    let excess = terminal.childElementCount - limit;
    if (excess <= 0) return;
    while (excess-- > 0 && terminal.firstElementChild) terminal.firstElementChild.remove();
    logs.count = terminal.childElementCount;
    logs.firstId = Number(terminal.firstElementChild?.dataset.id ?? logs.firstId);
    logs.exhausted = false;
    olderButton.disabled = false;
  }

  function appendLines(lines) {
    const fresh = lines.filter((line) => line.id > logs.renderedMaxId && matches(line));
    for (const line of lines) logs.lastId = Math.max(logs.lastId, line.id);
    if (!fresh.length) return;
    terminal.querySelector(':scope > [data-id="0"]')?.remove();
    const stick = logs.autoscroll && nearBottom();
    const fragment = document.createDocumentFragment();
    for (const line of fresh) fragment.append(lineElement(line));
    terminal.append(fragment);
    logs.renderedMaxId = Math.max(logs.renderedMaxId, fresh[fresh.length - 1].id);
    if (logs.firstId == null) logs.firstId = fresh[0].id;
    logs.count = terminal.childElementCount;
    trimLines();
    if (logs.autoscroll || stick) scrollToEnd();
    else newButton.hidden = false;
    updateLogCount();
  }

  function handleLiveLogs(lines) {
    if (!Array.isArray(lines) || !lines.length) return;
    if (logs.reloading) {
      logs.buffered.push(...lines);
      return;
    }
    appendLines(lines);
  }

  let reloadSeq = 0;
  async function reloadLogs() {
    if (!canLogs) return;
    const seq = ++reloadSeq;
    logs.reloading = true;
    logs.buffered = [];
    updateLogCount();
    const params = filterParams();
    params.set("limit", "500");
    try {
      const lines = await api(`/api/monitor/logs?${params}`);
      if (seq !== reloadSeq) return;
      terminal.replaceChildren();
      logs.firstId = null;
      logs.renderedMaxId = 0;
      logs.count = 0;
      logs.exhausted = lines.length < 500;
      olderButton.disabled = logs.exhausted;
      olderButton.title = logs.exhausted ? "Keine älteren Einträge vorhanden" : "Ältere Einträge nachladen";
      logs.reloading = false;
      appendLines(lines);
      if (logs.buffered.length) appendLines(logs.buffered);
      logs.buffered = [];
      if (!terminal.childElementCount) terminal.innerHTML = `<div class="ln muted" data-id="0">${filtered() ? "Keine passenden Einträge." : "Noch keine Einträge."}</div>`;
      setAutoscroll(true);
      updateLogCount();
    } catch (error) {
      if (seq !== reloadSeq) return;
      logs.reloading = false;
      toastError(error, "Protokoll konnte nicht geladen werden");
    }
  }

  async function loadOlder() {
    if (!canLogs || logs.exhausted || logs.firstId == null) return;
    const restore = setBusy(olderButton, "Lade …");
    const params = filterParams();
    params.set("before", String(logs.firstId));
    params.set("limit", "500");
    try {
      const lines = await api(`/api/monitor/logs?${params}`);
      logs.exhausted = lines.length < 500;
      if (lines.length) {
        terminal.querySelector('[data-id="0"]')?.remove();
        const previousHeight = terminal.scrollHeight;
        const fragment = document.createDocumentFragment();
        for (const line of lines) fragment.append(lineElement(line));
        terminal.prepend(fragment);
        terminal.scrollTop += terminal.scrollHeight - previousHeight;
        logs.firstId = lines[0].id;
        logs.count = terminal.childElementCount;
        if (logs.count > HARD_MAX_LINES) {
          setAutoscroll(false);
          while (terminal.childElementCount > HARD_MAX_LINES) terminal.lastElementChild.remove();
          logs.renderedMaxId = Number(terminal.lastElementChild?.dataset.id ?? logs.renderedMaxId);
          logs.count = terminal.childElementCount;
        }
        updateLogCount();
      } else toast("Keine älteren Einträge vorhanden.", "info", { timeout: 2500 });
    } catch (error) {
      toastError(error, "Ältere Einträge konnten nicht geladen werden");
    } finally {
      restore();
      olderButton.disabled = logs.exhausted;
      olderButton.title = logs.exhausted ? "Keine älteren Einträge vorhanden" : "Ältere Einträge nachladen";
    }
  }

  const savePrefs = () => {
    try {
      localStorage.setItem(LOG_PREFS, JSON.stringify({ level: logs.level, source: logs.source }));
    } catch {
      // Nicht kritisch.
    }
  };
  levelSelect.addEventListener("change", () => {
    logs.level = levelSelect.value;
    savePrefs();
    reloadLogs();
  });
  sourceSelect.addEventListener("change", () => {
    logs.source = sourceSelect.value;
    savePrefs();
    reloadLogs();
  });
  const onSearch = debounce(() => {
    const value = searchInput.value.trim();
    if (value === logs.search) return;
    logs.search = value;
    reloadLogs();
  }, 350);
  searchInput.addEventListener("input", onSearch);
  searchInput.addEventListener("keydown", (event) => {
    if (event.key === "Escape" && searchInput.value) {
      event.preventDefault();
      searchInput.value = "";
      onSearch();
    }
  });

  terminal.addEventListener("scroll", () => {
    const bottom = nearBottom();
    if (bottom && !logs.autoscroll) setAutoscroll(true);
    else if (!bottom && logs.autoscroll) {
      logs.autoscroll = false;
      autoscrollButton.setAttribute("aria-pressed", "false");
      autoscrollButton.classList.remove("text-brand-600", "dark:text-brand-300");
    }
  });
  terminal.addEventListener("keydown", (event) => {
    if (event.key === " " && !event.ctrlKey && !event.metaKey && !event.altKey) {
      event.preventDefault();
      setAutoscroll(!logs.autoscroll);
    } else if (event.key === "End") {
      event.preventDefault();
      setAutoscroll(true);
    }
  });
  autoscrollButton.addEventListener("click", () => setAutoscroll(!logs.autoscroll));
  newButton.addEventListener("click", () => setAutoscroll(true));
  olderButton.addEventListener("click", loadOlder);
  $("[data-log-copy]", root).addEventListener("click", async () => {
    const text = $$(".ln", terminal)
      .filter((line) => line.dataset.id !== "0")
      .map((line) => line.textContent)
      .join("\n");
    if (!text) {
      toast("Keine Zeilen zum Kopieren.", "info", { timeout: 2000 });
      return;
    }
    const ok = await copyText(text);
    toast(ok ? `${formatNumber(logs.count)} Zeilen kopiert.` : "Kopieren nicht möglich.", ok ? "success" : "warning", { timeout: 2500 });
  });
  $("[data-log-clear]", root).addEventListener("click", () => {
    terminal.replaceChildren();
    logs.count = 0;
    logs.firstId = null;
    logs.exhausted = true;
    olderButton.disabled = true;
    newButton.hidden = true;
    updateLogCount();
  });

  // ----------------------------------------------------------------------------------------------
  // Live-Verbindung (SSE) mit Wiederverbindung, Hintergrund-Pause und Abfrage-Rückfall
  // ----------------------------------------------------------------------------------------------

  const conn = $("[data-conn]", root);
  const CONN = {
    connecting: ["badge-gray", '<i class="fa-solid fa-circle-notch fa-spin"></i>Verbinde …', "Live-Verbindung wird aufgebaut"],
    live: ["badge-green", '<span class="size-1.5 animate-pulse rounded-full bg-emerald-500"></span>Live', "Live-Verbindung aktiv – Anzeige aktualisiert sich automatisch"],
    degraded: ["badge-yellow", '<i class="fa-solid fa-arrows-rotate"></i>Abfrage', "Live-Verbindung liefert keine Daten (z. B. durch einen puffernden Proxy) – Status wird regelmäßig abgefragt"],
    reconnecting: ["badge-yellow", '<i class="fa-solid fa-circle-notch fa-spin"></i>Verbinde neu …', "Verbindung unterbrochen – wird automatisch wiederhergestellt"],
    paused: ["badge-gray", '<i class="fa-solid fa-pause"></i>Pausiert', "Live-Verbindung ruht, solange der Tab im Hintergrund ist"],
    offline: ["badge-red", '<i class="fa-solid fa-plug-circle-xmark"></i>Getrennt', "Server nicht erreichbar – neuer Versuch folgt automatisch"],
    auth: ["badge-red", '<i class="fa-solid fa-lock"></i>Abgemeldet', "Sitzung abgelaufen – bitte neu anmelden"],
  };
  let connState = "";
  function setConn(state) {
    if (state === connState) return;
    connState = state;
    const [badgeClass, html, title] = CONN[state];
    conn.className = `badge ${badgeClass}`;
    conn.innerHTML = html;
    conn.title = title;
  }

  let source = null;
  let retryDelay = 3000;
  let retryTimer = null;
  let hiddenTimer = null;
  let authLost = false;

  function connect() {
    clearTimeout(retryTimer);
    source?.close();
    if (authLost) return;
    setConn("connecting");
    const params = new URLSearchParams({ topics: canLogs ? "status,logs" : "status" });
    if (logs.lastId > 0) params.set("lastEventId", String(logs.lastId));
    const stream = new EventSource(`/api/monitor/stream?${params}`);
    source = stream;
    stream.addEventListener("open", () => {
      retryDelay = 3000;
      setConn("live");
    });
    stream.addEventListener("status", (event) => {
      try {
        applyStatus(JSON.parse(event.data));
        if (connState !== "live") setConn("live");
      } catch {
        // Unvollständige Nachricht – nächste abwarten.
      }
    });
    stream.addEventListener("logs", (event) => {
      try {
        handleLiveLogs(JSON.parse(event.data));
      } catch {
        // ignorieren
      }
    });
    stream.addEventListener("error", () => {
      if (stream !== source) return;
      if (stream.readyState === EventSource.CLOSED) {
        // Endgültig geschlossen (z. B. HTTP-Fehler) – selbst mit wachsendem Abstand neu verbinden.
        source = null;
        setConn("offline");
        scheduleReconnect();
      } else setConn("reconnecting");
    });
  }

  async function scheduleReconnect() {
    clearTimeout(retryTimer);
    try {
      await api("/api/monitor/summary");
    } catch (error) {
      if (error instanceof ApiError && error.status === 401) {
        authLost = true;
        setConn("auth");
        return;
      }
    }
    retryTimer = setTimeout(() => {
      if (!document.hidden) connect();
    }, retryDelay);
    retryDelay = Math.min(retryDelay * 2, 60000);
  }

  document.addEventListener("visibilitychange", () => {
    if (document.hidden) {
      // Nach einer Minute im Hintergrund trennen: spart Serverlast und eine der wenigen HTTP/1.1-Verbindungen des Browsers.
      clearTimeout(hiddenTimer);
      hiddenTimer = setTimeout(() => {
        source?.close();
        source = null;
        setConn("paused");
      }, 60000);
      return;
    }
    clearTimeout(hiddenTimer);
    if (!source && !authLost) connect();
    if (Date.now() - jobs.loadedAt > 10000) loadJobs();
  });
  window.addEventListener("pagehide", () => {
    source?.close();
    source = null;
  });
  window.addEventListener("pageshow", (event) => {
    if (event.persisted && !source && !authLost) connect();
  });

  // Watchdog: Bleiben Statusmeldungen trotz offener Verbindung aus, wird per Abfrage aktualisiert.
  setInterval(async () => {
    if (document.hidden || authLost) return;
    if (Date.now() - lastStatusAt < 15000) return;
    try {
      const next = await api("/api/monitor/status");
      applyStatus(next);
      if (source?.readyState === EventSource.OPEN) setConn("degraded");
    } catch (error) {
      if (error instanceof ApiError && error.status === 401) {
        authLost = true;
        source?.close();
        setConn("auth");
      }
    }
  }, 5000);

  // Laufzeiten („seit …“) sekündlich fortschreiben.
  setInterval(() => {
    if (document.hidden) return;
    const now = Date.now();
    for (const element of $$("[data-since]", root)) {
      const started = Date.parse(element.dataset.since);
      if (!Number.isNaN(started)) element.textContent = formatDuration(Math.max(0, now - started));
    }
  }, 1000);

  // ----------------------------------------------------------------------------------------------
  // Tastenkürzel und Start
  // ----------------------------------------------------------------------------------------------

  if (canLogs) {
    registerShortcut("l", "Zum Live-Protokoll", () => {
      $("#logs").scrollIntoView({ block: "start", behavior: "smooth" });
      terminal.focus({ preventScroll: true });
    }, { group: "Verarbeitung" });
  }
  registerShortcut("r", "Jobliste aktualisieren", () => loadJobs(), { group: "Verarbeitung" });

  render();
  renderChips();
  updateLogCount();
  setAutoscroll(true);
  reloadLogs().then(() => {
    if (canLogs && (location.hash === "#logs" || logs.documentId || logs.jobId)) $("#logs").scrollIntoView({ block: "start" });
  });
  loadJobs();
  connect();
}
