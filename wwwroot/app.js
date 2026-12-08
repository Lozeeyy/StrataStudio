(() => {
  'use strict';

  const splashShownAt = performance.now();
  let splashDismissed = false;

  function setSplashStatus(text) {
    const el = document.getElementById('splash-status');
    if (el && text) el.textContent = text;
  }

  function dismissAppSplash() {
    if (splashDismissed) return;
    splashDismissed = true;
    const splash = document.getElementById('app-splash');
    if (!splash) return;
    const elapsed = performance.now() - splashShownAt;
    const minHoldMs = 650;
    const waitMs = Math.max(0, minHoldMs - elapsed);
    setTimeout(() => {
      splash.classList.add('splash-exit');
      setTimeout(() => splash.classList.add('hidden'), 380);
    }, waitMs);
  }

  setTimeout(() => dismissAppSplash(), 6000);

  const pendingRpc = new Map();
  let rpcSeq = 0;

  function rpc(method, params = null) {
    return new Promise((resolve, reject) => {
      const id = String(++rpcSeq);
      pendingRpc.set(id, { resolve, reject });
      window.chrome.webview.postMessage({ id, method, params });
    });
  }

  window.chrome.webview.addEventListener('message', (ev) => {
    const msg = ev.data;
    if (!msg) return;
    if (msg.event) {
      handleHostEvent(msg.event, msg.data);
      return;
    }
    const p = pendingRpc.get(msg.id);
    if (!p) return;
    pendingRpc.delete(msg.id);
    if (msg.ok) p.resolve(msg.data);
    else p.reject(new Error(msg.error || 'Unknown error'));
  });

  const state = {
    presets: [],
    activePresetId: '',
    studioSettings: {
      toolsEnabled: true,
      autoApproveTools: true,
      autoCompact: true,
      autoCompactThresholdPct: 72,
      maxAgentRounds: 50,
      verifyBuilds: false,
      progressDisplayMode: 'animation',
      optimizerKeepSamplers: true,
      disabledMcpServers: [],
      disabledSkills: []
    },
    projects: [],
    chats: [],
    models: [],
    modelsDir: '',
    mcpServers: [],
    skills: [],
    skillsDir: '',
    defaultWorkspaceDir: '',
    mcpConfigPath: '',
    engineStatus: { state: 'starting' },
    activeSettingsTab: 'general',
    logs: [],
    apiBaseUrl: 'http://127.0.0.1:8080',
    activeChatId: null,
    filterProjectId: null,
    attachments: [],
    isStreaming: false,
    abortController: null,
    editingPresetId: null,
    pendingSaveCode: null,
    approvalResolvers: new Map(),
    activeTurnEl: null,
    activeAssistantMsg: null,
    rafPending: false,
    autoFollow: true,
    isProgrammaticScroll: false,
    loopsDefaultCollapsed: localStorage.getItem('strata_loops_mode') === 'tidy',
    turnLoopOpen: new Map(),
    stepOpen: new Map(),
    compactCardOpen: new Map(),
    activityOpen: localStorage.getItem('strata_activity_open') === 'true',
    activityTab: ['preview', 'files', 'tasks'].includes(localStorage.getItem('strata_activity_tab'))
      ? localStorage.getItem('strata_activity_tab')
      : 'tasks',
    activityWide: localStorage.getItem('strata_activity_wide') === 'true',
    activityTasks: [],
    activityTaskOpen: new Map(),
    touchedFiles: [],
    workspaceFiles: [],
    workspaceFilesRoot: '',
    previewFile: null,
    previewState: { kind: 'empty', mode: 'live', fullPath: '', name: '', url: '', content: '', sizeBytes: 0, isHtml: false, isImage: false, isMarkdown: false, isBinary: false },
    dismissedPreviewTargets: (() => {
      try {
        const arr = JSON.parse(localStorage.getItem('strata_dismissed_previews') || '[]');
        return new Set(Array.isArray(arr) ? arr : []);
      } catch {
        return new Set();
      }
    })(),
    agentRun: { active: false, chatTitle: '', round: 0, maxRounds: 50, startedAt: 0, focus: '', trackStatus: '' },
    strataRules: { exists: false, path: '', content: '' },
    slashActiveIdx: 0,
    slashMatches: [],
    optimizing: false,
    explore: {
      category: 'popular',
      fitsOnly: false,
      models: [],
      hardware: null,
      selectedRepo: null,
      quantsData: null,
      selectedQuantIdx: 0,
      downloads: new Map(),
      llamaInstalled: false,
      installingLlama: false
    },
    compaction: {
      active: false,
      pct: 0,
      stage: '',
      detail: '',
      preview: '',
      startedAt: 0,
      done: false,
      hideTimer: null
    }
  };

  function fmtDuration(ms) {
    const n = Math.max(0, Math.round(ms || 0));
    return n < 1000 ? `${n}ms` : `${(n / 1000).toFixed(1)}s`;
  }

  function fmtK(n) {
    const num = Math.max(0, Math.round(n || 0));
    return num >= 1000 ? `${(num / 1000).toFixed(1)}K` : `${num}`;
  }

  let stepUidSeq = 0;
  function getStepUid(step) {
    if (!step._uid) step._uid = step.id || `su-${++stepUidSeq}`;
    return step._uid;
  }

  const CHEV_SVG = `<svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="9 18 15 12 9 6"/></svg>`;
  function spinnerSvg(extraCls = '') {
    return `<svg class="spinner-svg ${extraCls}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round"><circle cx="12" cy="12" r="9" opacity="0.22"/><path d="M21 12a9 9 0 0 0-9-9"/></svg>`;
  }
  function strataWaveHtml(extraCls = '') {
    return `<span class="strata-wave ${extraCls}" aria-hidden="true"><i></i><i></i><i></i><i></i></span>`;
  }

  function collapseWs(str) {
    return String(str || '').replace(/\s+/g, ' ').trim();
  }

  const $ = (id) => document.getElementById(id);

  function showToast(text) {
    const el = $('toast');
    el.textContent = text;
    el.classList.remove('hidden');
    clearTimeout(el._timer);
    el._timer = setTimeout(() => el.classList.add('hidden'), 3000);
  }

  function escapeHtml(str) {
    return String(str ?? '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function highlightCode(rawCode) {
    const src = String(rawCode ?? '');
    const tokenRe = /(\/\*[\s\S]*?\*\/|\/\/[^\n]*|#[^\n]*|"(?:\\[\s\S]|[^"\\])*"|'(?:\\[\s\S]|[^'\\])*'|\b(?:async|await|break|case|catch|class|const|continue|def|default|elif|else|enum|export|false|finally|fn|for|from|function|if|import|in|interface|let|namespace|new|null|None|private|public|return|static|struct|switch|this|throw|true|True|False|try|typeof|using|var|void|while|yield)\b|\b\d+(?:\.\d+)?\b)/g;
    let out = '';
    let last = 0;
    let m;
    while ((m = tokenRe.exec(src)) !== null) {
      if (m.index > last) out += escapeHtml(src.slice(last, m.index));
      const tok = m[0];
      let cls = 'tok-kw';
      if (tok.startsWith('//') || tok.startsWith('#') || tok.startsWith('/*')) cls = 'tok-com';
      else if (tok.startsWith('"') || tok.startsWith("'")) cls = 'tok-str';
      else if (/^\d/.test(tok)) cls = 'tok-num';
      out += `<span class="${cls}">${escapeHtml(tok)}</span>`;
      last = tokenRe.lastIndex;
    }
    if (last < src.length) out += escapeHtml(src.slice(last));
    return out;
  }

  function activePreset() {
    return state.presets.find((p) => p.id === state.activePresetId) || state.presets[0] || null;
  }

  function activeChat() {
    return state.chats.find((c) => c.id === state.activeChatId) || null;
  }

  function activeProjectForChat() {
    const chat = activeChat();
    if (chat?.projectId) {
      const byChat = state.projects.find((p) => p.id === chat.projectId);
      if (byChat) return byChat;
    }
    if (state.filterProjectId) {
      const byFilter = state.projects.find((p) => p.id === state.filterProjectId);
      if (byFilter) return byFilter;
    }
    return null;
  }

  // XSS-safe Markdown renderer with code block actions
  const codeBlockStore = new Map();
  let codeSeq = 0;

  function renderInline(escapedText) {
    let s = escapedText;
    const inlineCodes = [];
    s = s.replace(/`([^`]+)`/g, (_, code) => {
      const idx = inlineCodes.length;
      inlineCodes.push(`<code class="inline-code">${code}</code>`);
      return `\u0000IC${idx}\u0000`;
    });
    s = s.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
    s = s.replace(/\*([^*]+)\*/g, '<em>$1</em>');
    s = s.replace(/\u0000IC(\d+)\u0000/g, (_, i) => inlineCodes[Number(i)]);
    return s;
  }

  function guessExt(lang) {
    const map = {
      python: 'py', py: 'py', javascript: 'js', js: 'js', typescript: 'ts', ts: 'ts',
      csharp: 'cs', cs: 'cs', rust: 'rs', rs: 'rs', powershell: 'ps1', ps1: 'ps1',
      bash: 'sh', sh: 'sh', json: 'json', html: 'html', css: 'css', sql: 'sql',
      toml: 'toml', yaml: 'yaml', yml: 'yml', cpp: 'cpp', c: 'c', mq5: 'mq5'
    };
    return map[(lang || '').toLowerCase()] || 'txt';
  }

  function renderMarkdown(raw) {
    const src = String(raw ?? '').replace(/\r\n/g, '\n');
    const blocks = [];
    const textWithPlaceholders = src.replace(/```([a-zA-Z0-9_+-]*)\n([\s\S]*?)```/g, (_, lang, code) => {
      const blockId = `cb-${++codeSeq}`;
      const cleanCode = code.replace(/\n$/, '');
      codeBlockStore.set(blockId, { lang: lang || 'text', code: cleanCode });
      blocks.push({ blockId, lang: lang || 'text', code: cleanCode });
      return `\n\u0000CB${blocks.length - 1}\u0000\n`;
    });

    const lines = textWithPlaceholders.split('\n');
    const out = [];
    let inUl = false;
    let inOl = false;

    const closeLists = () => {
      if (inUl) { out.push('</ul>'); inUl = false; }
      if (inOl) { out.push('</ol>'); inOl = false; }
    };

    for (let i = 0; i < lines.length; i++) {
      const line = lines[i];
      const cbMatch = line.match(/^\u0000CB(\d+)\u0000$/);
      if (cbMatch) {
        closeLists();
        const b = blocks[Number(cbMatch[1])];
        out.push(
          `<div class="code-block" data-cb="${b.blockId}">` +
            `<div class="code-head"><span>${escapeHtml(b.lang)}</span>` +
            `<div class="code-actions">` +
            `<button class="btn btn-ghost btn-xs cb-copy" data-cb="${b.blockId}">Copy</button>` +
            `<button class="btn btn-ghost btn-xs cb-save" data-cb="${b.blockId}">Save to Project</button>` +
            `</div></div>` +
            `<pre><code>${highlightCode(b.code)}</code></pre>` +
          `</div>`
        );
        continue;
      }

      if (/^\s*$/.test(line)) { closeLists(); continue; }

      const hMatch = line.match(/^(#{1,4})\s+(.*)$/);
      if (hMatch) {
        closeLists();
        const lvl = hMatch[1].length;
        out.push(`<h${lvl}>${renderInline(escapeHtml(hMatch[2]))}</h${lvl}>`);
        continue;
      }

      if (line.startsWith('> ')) {
        closeLists();
        out.push(`<blockquote>${renderInline(escapeHtml(line.slice(2)))}</blockquote>`);
        continue;
      }

      const ulMatch = line.match(/^\s*[-*]\s+(.*)$/);
      if (ulMatch) {
        if (inOl) { out.push('</ol>'); inOl = false; }
        if (!inUl) { out.push('<ul>'); inUl = true; }
        out.push(`<li>${renderInline(escapeHtml(ulMatch[1]))}</li>`);
        continue;
      }

      const olMatch = line.match(/^\s*\d+\.\s+(.*)$/);
      if (olMatch) {
        if (inUl) { out.push('</ul>'); inUl = false; }
        if (!inOl) { out.push('<ol>'); inOl = true; }
        out.push(`<li>${renderInline(escapeHtml(olMatch[1]))}</li>`);
        continue;
      }

      closeLists();
      out.push(`<p>${renderInline(escapeHtml(line))}</p>`);
    }
    closeLists();
    return `<div class="md-body">${out.join('')}</div>`;
  }

  let engineLoadStartedAt = 0;
  let engineLoadTicker = null;

  function syncEngineLoadTicker() {
    if (state.engineStatus?.state === 'starting') {
      if (!engineLoadStartedAt) engineLoadStartedAt = performance.now();
      if (!engineLoadTicker) {
        engineLoadTicker = setInterval(() => {
          if (state.engineStatus?.state !== 'starting') {
            clearInterval(engineLoadTicker);
            engineLoadTicker = null;
            return;
          }
          if ((state.studioSettings?.progressDisplayMode || 'animation') === 'time') {
            renderEngineStatus();
          }
        }, 500);
      }
    } else {
      engineLoadStartedAt = 0;
      if (engineLoadTicker) {
        clearInterval(engineLoadTicker);
        engineLoadTicker = null;
      }
    }
  }

  function handleHostEvent(event, data) {
    if (event === 'engineStatus') {
      state.engineStatus = data;
      syncEngineLoadTicker();
      renderEngineStatus();
      if (!$('settings-modal')?.classList.contains('hidden')) {
        renderSettingsModelsList();
      }
    } else if (event === 'engineLog') {
      state.logs.push(data);
      if (state.logs.length > 300) state.logs.shift();
      if (!$('logs-drawer').classList.contains('hidden')) {
        $('logs-content').textContent = state.logs.join('\n');
        $('logs-content').scrollTop = $('logs-content').scrollHeight;
      }
    } else if (event === 'mcpState') {
      state.mcpServers = data || [];
      renderMcpControls();
    } else if (event === 'taskEvent') {
      handleTaskEvent(data);
    } else if (event === 'optimizerEvent') {
      handleOptimizerEvent(data);
    } else if (event === 'modelDownloadEvent') {
      handleModelDownloadEvent(data);
    } else if (event === 'llamaInstallEvent') {
      handleLlamaInstallEvent(data);
    }
  }

  function handleOptimizerEvent(data) {
    if (!data) return;
    const panel = $('optimize-panel');
    const stageEl = $('optimize-stage');
    const pctEl = $('optimize-pct');
    const fillEl = $('optimize-fill');
    const resEl = $('optimize-results');
    const optBtn = $('btn-preset-optimize');
    const cancelBtn = $('btn-optimize-cancel');
    if (!panel) return;

    panel.classList.remove('hidden');
    const pct = Math.max(0, Math.min(100, Math.round(data.pct || 0)));
    stageEl.textContent = data.stage || 'Benchmarking...';
    pctEl.textContent = `${pct}%`;
    fillEl.style.width = `${pct}%`;

    const rows = Array.isArray(data.results) ? data.results : [];
    const best = data.best || null;
    resEl.innerHTML = rows.map((r) => {
      if (r.isOnlineLookup) {
        return (
          `<div class="optimize-row best">` +
            `<span>Online Model Lookup</span>` +
            `<span>${escapeHtml(r.note || 'Done')}</span>` +
          `</div>`
        );
      }
      if (r.isLogicCheck) {
        return (
          `<div class="optimize-row ${r.ok ? 'best' : ''}">` +
            `<span>Logic sanity check · mtp=0 · ${formatCtxShort(r.ctx)} · ${String(r.kv).toUpperCase()}</span>` +
            `<span>${escapeHtml(r.note || (r.ok ? 'PASS' : 'WARN'))}</span>` +
          `</div>`
        );
      }
      const isBest = best && r.threads === best.threads && r.mtp === best.mtp && r.ctx === best.ctx && r.kv === best.kv && r.ok;
      return (
        `<div class="optimize-row ${isBest ? 'best' : ''}">` +
          `<span>${r.threads}t · mtp=${r.mtp} · ${formatCtxShort(r.ctx)} · ${String(r.kv).toUpperCase()}</span>` +
          `<span>${r.ok ? (Number(r.tokensPerSec) > 0 ? `${Number(r.tokensPerSec).toFixed(1)} tok/s` : (r.note || 'ok')) : (r.note || 'failed')}</span>` +
        `</div>`
      );
    }).join('');

    if (cancelBtn) cancelBtn.classList.toggle('hidden', Boolean(data.done));
    if (optBtn) {
      optBtn.disabled = !data.done;
      optBtn.textContent = data.done ? '⚡ Auto-Optimize' : 'Benchmarking...';
    }

    if (data.done) {
      state.optimizing = false;
      if (!data.cancelled && best) {
        $('p-ctx').value = String(best.ctx);
        syncPresetCtxLabel(best.ctx);
        $('p-kv').value = best.kv;
        $('p-threads').value = best.threads;
        $('p-mtp').value = best.mtp;
        $('p-chunk').value = best.chunk;
        $('p-short').value = best.shortThreshold;
        $('p-cacheram').value = best.cacheRam;
        $('p-vrammargin').value = best.vramMargin;
        if (best.reasoningEffort) $('p-effort').value = best.reasoningEffort;
        const keepSamplers = state.studioSettings?.optimizerKeepSamplers !== false;
        if (!keepSamplers) {
          if (best.temperature != null) $('p-temp').value = best.temperature;
          if (best.topP != null) $('p-topp').value = best.topP;
          if (best.topK != null) $('p-topk').value = best.topK;
          if ($('p-minp') && best.minP != null) $('p-minp').value = best.minP;
          if (best.maxTokens != null) $('p-maxtok').value = best.maxTokens;
          if (best.repeatPenalty != null) $('p-rep').value = best.repeatPenalty;
          if ($('p-pres') && best.presencePenalty != null) $('p-pres').value = best.presencePenalty;
          if ($('p-dry') && best.dryMultiplier != null) $('p-dry').value = best.dryMultiplier;
        }
        if ($('p-backend') && best.engineBackend) $('p-backend').value = 'auto';
        updateRestartHint();
        const modeTag = best.mode === 'logic' ? 'Logic' : (best.mode === 'speed' ? 'Speed' : 'Balanced');
        const logicTag = best.logicCheckPassed != null ? (best.logicCheckPassed ? ' · Logic PASS' : ' · Logic WARN') : '';
        const tokPart = Number(best.tokensPerSec) > 0 ? ` (${Number(best.tokensPerSec).toFixed(1)} tok/s)` : '';
        const samplerPart = keepSamplers ? 'Samplers preserved' : `temp=${best.temperature}`;
        showToast(`[${modeTag}] ${best.threads}t, ${formatCtxShort(best.ctx)} ${String(best.kv).toUpperCase()}, ${samplerPart}${tokPart}${logicTag}`);
      }
    }
  }

  let activityTicker = null;
  function syncActivityTicker() {
    const hasRunning = state.agentRun.active || state.activityTasks.some((t) => t.status === 'running');
    if (hasRunning && !activityTicker) {
      activityTicker = setInterval(() => {
        if (!state.agentRun.active && !state.activityTasks.some((t) => t.status === 'running')) {
          clearInterval(activityTicker);
          activityTicker = null;
          return;
        }
        renderActivityAgentCard();
        document.querySelectorAll('#activity-tasks-list .task-card.running .task-badge.run').forEach((badge) => {
          const card = badge.closest('.task-card');
          const task = state.activityTasks.find((t) => t.id === card?.dataset.taskId);
          if (task) badge.textContent = fmtDuration(Date.now() - (task.startedAt || Date.now()));
        });
      }, 800);
    } else if (!hasRunning && activityTicker) {
      clearInterval(activityTicker);
      activityTicker = null;
    }
  }

  function applyActivitySidebarOpen() {
    const tab = ['preview', 'files', 'tasks'].includes(state.activityTab) ? state.activityTab : 'tasks';
    state.activityTab = tab;
    const sb = $('activity-sidebar');
    const tasksBtn = $('btn-toggle-activity');
    const filesBtn = $('btn-toggle-files');
    const prevBtn = $('btn-toggle-preview');
    const tabPreview = $('btn-tab-preview');
    const tabFiles = $('btn-tab-files');
    const tabTasks = $('btn-tab-tasks');
    const panePreview = $('activity-preview-pane');
    const paneFiles = $('activity-files-pane');
    const paneTasks = $('activity-tasks-pane');
    const btnRefresh = $('btn-files-refresh');
    const btnClear = $('btn-activity-clear');
    const btnWide = $('btn-activity-wide');

    if (sb) {
      sb.classList.toggle('collapsed', !state.activityOpen);
      const hasRichPreview = tab === 'preview' && (state.previewState.kind === 'html' || state.previewState.kind === 'url');
      sb.classList.toggle('preview-open', Boolean(state.activityOpen && tab === 'preview'));
      sb.classList.toggle('wide-preview', Boolean(state.activityOpen && tab === 'preview' && (state.activityWide || hasRichPreview)));
    }
    if (tasksBtn) tasksBtn.classList.toggle('active-pane', Boolean(state.activityOpen && tab === 'tasks'));
    if (filesBtn) filesBtn.classList.toggle('active-pane', Boolean(state.activityOpen && tab === 'files'));
    if (prevBtn) prevBtn.classList.toggle('active-pane', Boolean(state.activityOpen && tab === 'preview'));
    if (tabPreview) tabPreview.classList.toggle('active', tab === 'preview');
    if (tabFiles) tabFiles.classList.toggle('active', tab === 'files');
    if (tabTasks) tabTasks.classList.toggle('active', tab === 'tasks');
    if (panePreview) panePreview.classList.toggle('hidden', tab !== 'preview');
    if (paneFiles) paneFiles.classList.toggle('hidden', tab !== 'files');
    if (paneTasks) paneTasks.classList.toggle('hidden', tab !== 'tasks');
    if (btnRefresh) btnRefresh.classList.toggle('hidden', tab !== 'files');
    if (btnClear) btnClear.classList.toggle('hidden', tab !== 'tasks');
    if (btnWide) btnWide.classList.toggle('hidden', tab !== 'preview');

    localStorage.setItem('strata_activity_open', String(state.activityOpen));
    localStorage.setItem('strata_activity_tab', tab);
  }

  function openRightSidebarTab(tab) {
    state.activityTab = ['preview', 'files', 'tasks'].includes(tab) ? tab : 'tasks';
    state.activityOpen = true;
    applyActivitySidebarOpen();
    if (state.activityTab === 'files') {
      refreshSidebarWorkspaceFiles();
    } else if (state.activityTab === 'preview') {
      refreshSidebarWorkspaceFiles();
      renderPreviewTargetsStrip();
      if (state.previewState.kind === 'empty') {
        const targets = collectPreviewTargets();
        if (targets.length) {
          const first = targets[0];
          if (first.type === 'url') openUrlPreview(first.target);
          else openFilePreview(first.target);
        }
      }
    }
  }

  function toggleRightSidebarTab(tab) {
    const target = ['preview', 'files', 'tasks'].includes(tab) ? tab : 'tasks';
    if (state.activityOpen && state.activityTab === target) {
      state.activityOpen = false;
      applyActivitySidebarOpen();
    } else {
      openRightSidebarTab(target);
    }
  }

  function renderActivityTopButton() {
    const btn = $('btn-toggle-activity');
    const dot = $('activity-btn-indicator');
    const lbl = $('activity-btn-label');
    if (!btn || !dot || !lbl) return;
    const runningTasks = state.activityTasks.filter((t) => t.status === 'running').length;
    const activeTotal = runningTasks + (state.agentRun.active ? 1 : 0) + (state.compaction.active ? 1 : 0);
    const isBusy = activeTotal > 0;
    btn.classList.toggle('btn-activity-running', isBusy);
    dot.classList.toggle('running', isBusy);
    lbl.textContent = runningTasks > 0
      ? `Tasks (${runningTasks})`
      : (isBusy ? 'Tasks · Live' : 'Tasks');
  }

  function renderActivityAgentCard() {
    const card = $('activity-agent-card');
    const stopBtn = $('btn-activity-stop-agent');
    if (!card || !stopBtn) return;

    const r = state.agentRun;
    card.classList.toggle('running', Boolean(r.active));
    stopBtn.classList.toggle('hidden', !r.active);

    if (!r.active) {
      card.innerHTML = `<div class="list-item-sub">Agent idle — ready for tasks.</div>`;
      return;
    }

    const elapsed = fmtDuration(Date.now() - (r.startedAt || Date.now()));
    const ts = String(r.trackStatus || '');
    const pillCls = ts.toLowerCase().includes('paused')
      ? ' paused'
      : (ts.toLowerCase().includes('redirect') || ts.toLowerCase().includes('nudge') ? ' warn' : '');
    const trackHtml = ts
      ? `<div class="activity-track-pill${pillCls}">${escapeHtml(ts)}</div>`
      : '';
    const roundLbl = r.maxRounds > 0 ? `Round ${r.round}/${r.maxRounds}` : `Round ${r.round} (∞)`;
    card.innerHTML =
      `<div class="activity-agent-top">` +
        `<div class="activity-agent-title">${strataWaveHtml('sm')}<span>${roundLbl}</span></div>` +
        `<span class="task-badge run tabular">${escapeHtml(elapsed)}</span>` +
      `</div>` +
      `<div class="activity-agent-focus">${escapeHtml(r.focus || 'Working...')}</div>` +
      trackHtml +
      `<div class="activity-agent-meta">` +
        `<span>${escapeHtml((r.chatTitle || 'Active chat').slice(0, 28))}</span>` +
        `<span class="tabular">${escapeHtml($('ctx-pill')?.textContent || '')}</span>` +
      `</div>`;
  }

  function normalizeFileOp(rawOp) {
    const op = String(rawOp || 'edit').toLowerCase().replace(/^filesystem__/, '');
    if (op === 'write_file' || op === 'new' || op === 'write') {
      return { label: 'NEW', cls: 'op-new', raw: 'write_file' };
    }
    if (op === 'create_directory' || op === 'dir') {
      return { label: 'DIR', cls: 'op-dir', raw: 'create_directory' };
    }
    if (op === 'move_file' || op === 'move') {
      return { label: 'MOVE', cls: 'op-move', raw: 'move_file' };
    }
    return { label: 'EDIT', cls: 'op-edit', raw: 'edit_file' };
  }

  function activeWorkspaceRoot() {
    return activeProjectForChat()?.folderPath || state.defaultWorkspaceDir || '';
  }

  function toDisplayRelativePath(fullPath, rootPath) {
    const normFull = String(fullPath || '').trim();
    const normRoot = String(rootPath || '').trim().replace(/[\\/]+$/, '');
    if (normRoot && normFull.toLowerCase().startsWith(normRoot.toLowerCase())) {
      const rest = normFull.slice(normRoot.length).replace(/^[\\/]+/, '');
      if (rest) return rest;
    }
    return normFull;
  }

  function splitPathParts(relOrFull) {
    const s = String(relOrFull || '');
    const idx = Math.max(s.lastIndexOf('\\'), s.lastIndexOf('/'));
    if (idx < 0) return { name: s, dir: '' };
    return { name: s.slice(idx + 1), dir: s.slice(0, idx) };
  }

  function hydrateTouchedFilesFromChat(chat) {
    const ordered = [];
    const seen = new Map();
    const msgs = Array.isArray(chat?.messages) ? chat.messages : [];
    for (const m of msgs) {
      const steps = Array.isArray(m?.steps) ? m.steps : [];
      for (const s of steps) {
        if (!s || s.type !== 'tool' || s.isError) continue;
        if (
          s.name !== 'filesystem__write_file' &&
          s.name !== 'filesystem__edit_file' &&
          s.name !== 'filesystem__create_directory' &&
          s.name !== 'filesystem__move_file'
        ) {
          continue;
        }
        let args = null;
        try {
          args = s.arguments ? JSON.parse(s.arguments) : null;
        } catch {
          args = null;
        }
        const fp = String(args?.destination || args?.path || '').trim();
        if (!fp) continue;
        const key = fp.toLowerCase();
        const op = s.name.replace('filesystem__', '');
        const existing = seen.get(key);
        const finalOp = existing && existing.op === 'write_file' && op === 'edit_file' ? 'write_file' : op;
        const entry = { path: fp, op: finalOp, timestamp: m.timestamp || Date.now() };
        seen.set(key, entry);
        ordered.push(key);
      }
    }
    const result = [];
    const added = new Set();
    for (let i = ordered.length - 1; i >= 0 && result.length < 60; i--) {
      const key = ordered[i];
      if (added.has(key)) continue;
      added.add(key);
      result.push(seen.get(key));
    }
    state.touchedFiles = result;
    renderActivityFiles();
    renderPreviewTargetsStrip();
  }

  function recordTouchedFile(filePath, op) {
    if (!filePath || typeof filePath !== 'string') return;
    const norm = filePath.trim();
    if (!norm) return;
    const prev = state.touchedFiles.find((f) => f.path.toLowerCase() === norm.toLowerCase());
    const normalized = normalizeFileOp(op).raw;
    const finalOp = prev && prev.op === 'write_file' && normalized === 'edit_file' ? 'write_file' : normalized;
    state.touchedFiles = state.touchedFiles.filter((f) => f.path.toLowerCase() !== norm.toLowerCase());
    state.touchedFiles.unshift({ path: norm, op: finalOp, timestamp: Date.now() });
    if (state.touchedFiles.length > 60) state.touchedFiles.length = 60;
    renderActivityFiles();
    renderWorkspaceFilesList();
    renderPreviewTargetsStrip();
    if (state.previewState.fullPath && state.previewState.fullPath.toLowerCase() === norm.toLowerCase() && finalOp !== 'create_directory') {
      openFilePreview(norm, true);
    }
  }

  function buildFileRowHtml(fullPath, displayRel, badgeMeta, extraActions = true) {
    const { name, dir } = splitPathParts(displayRel);
    const isSel = Boolean(state.previewFile && state.previewFile.fullPath.toLowerCase() === String(fullPath || '').toLowerCase());
    const badgeHtml = badgeMeta
      ? `<span class="file-op-badge ${escapeHtml(badgeMeta.cls)}">${escapeHtml(badgeMeta.label)}</span>`
      : '';
    const revealHtml = extraActions
      ? `<button type="button" class="file-reveal-btn" data-reveal-file="${escapeHtml(fullPath)}" title="Reveal in Windows Explorer">↗</button>`
      : '';
    return (
      `<div class="activity-file-row${isSel ? ' selected' : ''}" data-preview-file="${escapeHtml(fullPath)}" data-file-op="${escapeHtml(badgeMeta?.raw || 'file')}" title="${escapeHtml(fullPath)}">` +
        `<div class="activity-file-main">` +
          `<span class="activity-file-name">${escapeHtml(name || displayRel)}</span>` +
          (dir ? `<span class="activity-file-sub">${escapeHtml(dir)}</span>` : '') +
        `</div>` +
        `<div class="activity-file-actions">` +
          badgeHtml +
          revealHtml +
        `</div>` +
      `</div>`
    );
  }

  function renderActivityFiles() {
    const list = $('activity-files-list');
    const countEl = $('activity-files-count');
    const tabCount = $('activity-files-tab-count');
    const btnLbl = $('files-btn-label');
    const n = state.touchedFiles.length;
    if (countEl) countEl.textContent = String(n);
    if (tabCount) tabCount.textContent = String(n);
    if (btnLbl) btnLbl.textContent = n > 0 ? `Files (${n})` : 'Files';
    if (!list) return;

    if (!n) {
      list.innerHTML = `<div class="list-item-sub" style="padding:4px 2px">No files created or edited in this chat yet.</div>`;
      return;
    }

    const root = activeWorkspaceRoot();
    list.innerHTML = state.touchedFiles.map((f) => {
      const rel = toDisplayRelativePath(f.path, root);
      const badge = normalizeFileOp(f.op);
      return buildFileRowHtml(f.path, rel, badge, true);
    }).join('');
  }

  function renderWorkspaceFilesList() {
    const list = $('files-workspace-list');
    const countEl = $('files-workspace-count');
    const rootEl = $('files-workspace-root');
    if (rootEl) {
      rootEl.textContent = state.workspaceFilesRoot || 'No active workspace';
      rootEl.title = state.workspaceFilesRoot || '';
    }
    const query = ($('files-filter-input')?.value || '').trim().toLowerCase();
    const touchedMap = new Map(state.touchedFiles.map((f) => [f.path.toLowerCase(), normalizeFileOp(f.op)]));
    const filtered = (state.workspaceFiles || []).filter(
      (f) => !query || String(f.relativePath || '').toLowerCase().includes(query)
    );
    if (countEl) countEl.textContent = String(filtered.length);
    if (!list) return;

    if (!filtered.length) {
      list.innerHTML = `<div class="list-item-sub" style="padding:4px 2px">${query ? 'No matching files.' : 'No workspace files found.'}</div>`;
      return;
    }

    list.innerHTML = filtered
      .map((f) => buildFileRowHtml(f.fullPath, f.relativePath, touchedMap.get(String(f.fullPath || '').toLowerCase()) || null, true))
      .join('');
  }

  async function refreshSidebarWorkspaceFiles() {
    const root = activeWorkspaceRoot();
    state.workspaceFilesRoot = root;
    if (!root) {
      state.workspaceFiles = [];
      renderWorkspaceFilesList();
      return;
    }
    try {
      const files = await rpc('listProjectFiles', { folderPath: root });
      state.workspaceFiles = Array.isArray(files) ? files : [];
    } catch {
      state.workspaceFiles = [];
    }
    renderWorkspaceFilesList();
    renderPreviewTargetsStrip();
  }

  function saveDismissedPreviewTargets() {
    try {
      const arr = [...state.dismissedPreviewTargets].slice(-100);
      state.dismissedPreviewTargets = new Set(arr);
      localStorage.setItem('strata_dismissed_previews', JSON.stringify(arr));
    } catch { }
  }

  function normalizePreviewUrl(rawUrl) {
    try {
      const u = new URL(String(rawUrl || '').trim());
      for (const k of ['v', '_cb', 'cb', 't', 'dlgtest', 'test']) {
        u.searchParams.delete(k);
      }
      const q = u.searchParams.toString();
      return `${u.origin}${u.pathname}${q ? '?' + q : ''}`;
    } catch {
      return String(rawUrl || '').trim();
    }
  }

  function collectPreviewTargets() {
    const out = [];
    const seen = new Set();
    const pushTarget = (type, target, label, icon) => {
      const normTarget = type === 'url' ? normalizePreviewUrl(target) : String(target || '').trim();
      const key = `${type}:${normTarget.toLowerCase()}`;
      if (!normTarget || seen.has(key) || state.dismissedPreviewTargets.has(key)) return;
      seen.add(key);
      out.push({ key, type, target: normTarget, label, icon });
    };

    const root = activeWorkspaceRoot();
    const touchedHtml = [];
    const touchedOther = [];
    for (const f of state.touchedFiles || []) {
      if (f.op === 'create_directory') continue;
      const rel = toDisplayRelativePath(f.path, root);
      const ext = (f.path.split('.').pop() || '').toLowerCase();
      if (ext === 'html' || ext === 'htm') touchedHtml.push({ p: f.path, rel });
      else touchedOther.push({ p: f.path, rel, ext });
    }
    for (const x of touchedHtml) pushTarget('file', x.p, x.rel, '⚡');

    for (const wf of state.workspaceFiles || []) {
      const ext = (wf.relativePath.split('.').pop() || '').toLowerCase();
      if (ext === 'html' || ext === 'htm') {
        pushTarget('file', wf.fullPath, wf.relativePath, '⚡');
      }
    }

    const urlRe = /https?:\/\/(?:localhost|127\.0\.0\.1):\d+(?:\/[^\s"'`<>)]*)?/gi;
    const urlCandidates = [];
    const chat = activeChat();
    for (const m of [...(chat?.messages || [])].reverse()) {
      const steps = Array.isArray(m?.steps) ? m.steps : [];
      for (const s of [...steps].reverse()) {
        if (s?.type !== 'tool') continue;
        const blob = `${s.arguments || ''}\n${s.result || ''}`;
        const matches = blob.match(urlRe) || [];
        for (const u of matches) urlCandidates.push(u);
      }
    }
    for (const t of [...(state.activityTasks || [])].reverse()) {
      const blob = `${t.title || ''}\n${t.output || ''}`;
      const matches = blob.match(urlRe) || [];
      for (const u of matches) urlCandidates.push(u);
    }
    let urlCount = 0;
    for (const u of urlCandidates) {
      if (urlCount >= 2) break;
      const before = out.length;
      const norm = normalizePreviewUrl(u);
      pushTarget('url', norm, norm.replace(/^https?:\/\//i, ''), '🌐');
      if (out.length > before) urlCount++;
    }

    for (const x of touchedOther) {
      const icon = ['png', 'jpg', 'jpeg', 'gif', 'webp', 'svg'].includes(x.ext)
        ? '🖼️'
        : (x.ext === 'md' ? '📝' : '📄');
      pushTarget('file', x.p, x.rel, icon);
    }

    return out.slice(0, 12);
  }

  function renderPreviewTargetsStrip() {
    const strip = $('preview-targets-strip');
    if (!strip) return;
    const targets = collectPreviewTargets();
    if (!targets.length) {
      strip.classList.add('hidden');
      strip.innerHTML = '';
      return;
    }
    strip.classList.remove('hidden');
    const curTarget = state.previewState.kind === 'url'
      ? normalizePreviewUrl(state.previewState.url).toLowerCase()
      : (state.previewState.fullPath || '').toLowerCase();
    const chipsHtml = targets.map((t) => {
      const active = curTarget && curTarget === String(t.target || '').toLowerCase();
      return (
        `<div class="preview-target-chip${active ? ' active' : ''}" title="${escapeHtml(t.target)}">` +
          `<button type="button" class="preview-chip-open" data-preview-target-type="${escapeHtml(t.type)}" data-preview-target="${escapeHtml(t.target)}">${t.icon} ${escapeHtml(t.label)}</button>` +
          `<button type="button" class="preview-chip-close" data-dismiss-preview-key="${escapeHtml(t.key)}" title="Close tab">×</button>` +
        `</div>`
      );
    }).join('');
    const clearBtn = `<button type="button" class="preview-clear-btn" data-clear-preview-tabs="1" title="Close all preview tabs">Clear</button>`;
    strip.innerHTML = chipsHtml + clearBtn;
  }

  function renderPreviewStage() {
    const ps = state.previewState;
    const frame = $('live-preview-frame');
    const imgWrap = $('preview-image-wrap');
    const imgEl = $('preview-image-el');
    const mdEl = $('preview-markdown-body');
    const codeEl = $('file-preview-code');
    const emptyEl = $('preview-empty-state');
    const toolbar = $('preview-file-toolbar');
    const urlInput = $('preview-url-input');
    const modeBtn = $('btn-preview-mode');
    const attachBtn = $('btn-preview-attach');
    const copyBtn = $('btn-preview-copy');
    const openBtn = $('btn-preview-open');
    const revBtn = $('btn-preview-reveal');

    if (frame) frame.classList.add('hidden');
    if (imgWrap) imgWrap.classList.add('hidden');
    if (mdEl) mdEl.classList.add('hidden');
    if (codeEl) codeEl.classList.add('hidden');
    if (emptyEl) emptyEl.classList.add('hidden');

    if (ps.kind === 'empty') {
      if (toolbar) toolbar.classList.add('hidden');
      if (emptyEl) emptyEl.classList.remove('hidden');
      if (urlInput && urlInput.value) urlInput.value = '';
      if (frame) frame.removeAttribute('src');
      return;
    }

    if (toolbar) toolbar.classList.remove('hidden');
    if ($('file-preview-name')) {
      $('file-preview-name').textContent = ps.name || ps.url || 'Preview';
      $('file-preview-name').title = ps.fullPath || ps.url || '';
    }

    const isFile = ps.kind !== 'url' && Boolean(ps.fullPath);
    if (attachBtn) attachBtn.classList.toggle('hidden', !isFile || ps.isBinary);
    if (copyBtn) copyBtn.classList.toggle('hidden', !ps.content);
    if (openBtn) openBtn.classList.toggle('hidden', !isFile);
    if (revBtn) revBtn.classList.toggle('hidden', !isFile);

    if (ps.kind === 'url') {
      if ($('file-preview-meta')) $('file-preview-meta').textContent = 'Live Browser View';
      if (urlInput) urlInput.value = ps.url;
      if (modeBtn) modeBtn.classList.add('hidden');
      if (frame) {
        frame.src = ps.url;
        frame.classList.remove('hidden');
      }
      renderPreviewTargetsStrip();
      return;
    }

    const lines = ps.content ? ps.content.split(/\r?\n/).length : 0;
    const kb = Math.max(0.1, (ps.sizeBytes || ps.content?.length || 0) / 1024).toFixed(1);
    if ($('file-preview-meta')) {
      $('file-preview-meta').textContent = ps.isImage && ps.isBinary
        ? `${kb} KB · Image`
        : `${lines} lines · ${kb} KB`;
    }
    if (urlInput) urlInput.value = toDisplayRelativePath(ps.fullPath, activeWorkspaceRoot());

    if (ps.isHtml) {
      if (modeBtn) {
        modeBtn.classList.remove('hidden');
        modeBtn.textContent = ps.mode === 'live' ? 'View Source' : 'Live App';
      }
      if (ps.mode === 'live') {
        if (frame) {
          frame.src = ps.url;
          frame.classList.remove('hidden');
        }
      } else if (codeEl) {
        codeEl.innerHTML = highlightCode(ps.content || '');
        codeEl.classList.remove('hidden');
      }
    } else if (ps.isImage) {
      if (modeBtn) {
        modeBtn.classList.toggle('hidden', ps.isBinary);
        if (!ps.isBinary) modeBtn.textContent = ps.mode === 'live' ? 'View Source' : 'Rendered';
      }
      if (ps.mode === 'live' || ps.isBinary) {
        if (imgEl && imgWrap) {
          imgEl.src = ps.url;
          imgWrap.classList.remove('hidden');
        }
      } else if (codeEl) {
        codeEl.innerHTML = highlightCode(ps.content || '');
        codeEl.classList.remove('hidden');
      }
    } else if (ps.isMarkdown) {
      if (modeBtn) {
        modeBtn.classList.remove('hidden');
        modeBtn.textContent = ps.mode === 'live' ? 'View Source' : 'Rendered';
      }
      if (ps.mode === 'live' && mdEl) {
        mdEl.innerHTML = renderMarkdown(ps.content || '');
        mdEl.classList.remove('hidden');
      } else if (codeEl) {
        codeEl.innerHTML = highlightCode(ps.content || '');
        codeEl.classList.remove('hidden');
      }
    } else {
      if (modeBtn) modeBtn.classList.add('hidden');
      if (codeEl) {
        if (ps.isBinary) codeEl.textContent = `[Binary file · ${kb} KB — click Open or Explorer above to inspect]`;
        else codeEl.innerHTML = highlightCode(ps.content || '');
        codeEl.classList.remove('hidden');
      }
    }
    renderPreviewTargetsStrip();
  }

  function closeFilePreview() {
    state.previewFile = null;
    state.previewState = { kind: 'empty', mode: 'live', fullPath: '', name: '', url: '', content: '', sizeBytes: 0, isHtml: false, isImage: false, isMarkdown: false, isBinary: false };
    renderPreviewStage();
    applyActivitySidebarOpen();
    renderActivityFiles();
    renderWorkspaceFilesList();
    renderPreviewTargetsStrip();
  }

  function openUrlPreview(rawUrl) {
    let url = String(rawUrl || '').trim();
    if (!url) return;
    if (/^localhost(:\d+)?(\/|$)/i.test(url) || /^127\.0\.0\.1(:\d+)?(\/|$)/.test(url)) {
      url = `http://${url}`;
    } else if (!/^https?:\/\//i.test(url)) {
      url = `http://${url}`;
    }
    const norm = normalizePreviewUrl(url);
    state.dismissedPreviewTargets.delete(`url:${norm.toLowerCase()}`);
    saveDismissedPreviewTargets();
    state.previewFile = null;
    state.previewState = {
      kind: 'url',
      mode: 'live',
      fullPath: '',
      name: norm,
      url,
      content: '',
      sizeBytes: 0,
      isHtml: false,
      isImage: false,
      isMarkdown: false,
      isBinary: false
    };
    state.activityOpen = true;
    state.activityTab = 'preview';
    applyActivitySidebarOpen();
    rpc('clearPreviewCache').catch(() => {}).finally(() => {
      renderPreviewStage();
    });
  }

  async function openFilePreview(fullPath, silent = false) {
    if (!fullPath) return;
    if (!silent) {
      state.dismissedPreviewTargets.delete(`file:${String(fullPath).trim().toLowerCase()}`);
      saveDismissedPreviewTargets();
    }
    try {
      const info = await rpc('getPreviewInfo', { fullPath, workspaceRoot: activeWorkspaceRoot() });
      const kind = info.isHtml ? 'html' : (info.isImage ? 'image' : (info.isMarkdown ? 'markdown' : 'code'));
      const keepSameMode = state.previewState.fullPath &&
        state.previewState.fullPath.toLowerCase() === String(info.fullPath || '').toLowerCase() &&
        state.previewState.kind === kind;
      const mode = keepSameMode ? state.previewState.mode : (kind === 'code' ? 'source' : 'live');

      state.previewFile = { fullPath: info.fullPath, name: info.name, content: info.content || '' };
      state.previewState = {
        kind,
        mode,
        fullPath: info.fullPath,
        name: info.name,
        url: info.url || '',
        content: info.content || '',
        sizeBytes: info.sizeBytes || 0,
        isHtml: Boolean(info.isHtml),
        isImage: Boolean(info.isImage),
        isMarkdown: Boolean(info.isMarkdown),
        isBinary: Boolean(info.isBinary)
      };

      if (!silent || !state.activityOpen) {
        state.activityOpen = true;
        state.activityTab = 'preview';
      }
      applyActivitySidebarOpen();
      renderPreviewStage();
      renderActivityFiles();
      renderWorkspaceFilesList();
    } catch (err) {
      if (!silent) showToast(`Preview failed: ${err.message}`);
    }
  }

  function createTaskCardElement(task) {
    const card = document.createElement('div');
    card.className = 'task-card';
    card.dataset.taskId = task.id;
    card.innerHTML =
      `<div class="task-card-head">` +
        `<button type="button" class="task-card-toggle" data-toggle-task="${escapeHtml(task.id)}">` +
          `<span class="task-icon"></span>` +
          `<span class="task-card-title"></span>` +
        `</button>` +
        `<div class="task-card-right">` +
          `<span class="task-badge tabular"></span>` +
          `<button type="button" class="task-send-chat hidden" data-send-task-chat="${escapeHtml(task.id)}" title="Send output to chat">→ Chat</button>` +
          `<button type="button" class="btn btn-danger btn-xs task-kill-btn hidden" data-kill-task="${escapeHtml(task.id)}">Kill</button>` +
          `<span class="task-card-chevron">${CHEV_SVG}</span>` +
        `</div>` +
      `</div>` +
      `<div class="task-collapse">` +
        `<div class="task-collapse-inner">` +
          `<div class="task-cwd hidden"></div>` +
          `<pre class="task-terminal"></pre>` +
        `</div>` +
      `</div>`;
    return card;
  }

  function syncTaskCardElement(card, task) {
    const isRunning = task.status === 'running';
    const isErr = task.status === 'error' || task.status === 'cancelled' || task.status === 'timeout';
    const isOpen = state.activityTaskOpen.has(task.id) ? state.activityTaskOpen.get(task.id) : isRunning;

    card.classList.toggle('running', isRunning);
    card.classList.toggle('open', Boolean(isOpen));

    const iconEl = card.querySelector('.task-icon');
    const iconMode = isRunning ? 'spin' : (isErr ? 'err' : 'ok');
    if (iconEl.dataset.mode !== iconMode) {
      iconEl.className = `task-icon step-icon ${isRunning ? 'think' : (isErr ? 'err' : 'ok')}`;
      iconEl.innerHTML = isRunning ? spinnerSvg('sm tool') : (isErr ? '✕' : '✓');
      iconEl.dataset.mode = iconMode;
    }

    const titleEl = card.querySelector('.task-card-title');
    if (titleEl.textContent !== task.title) titleEl.textContent = task.title;

    const badgeEl = card.querySelector('.task-badge');
    badgeEl.className = `task-badge tabular ${isRunning ? 'run' : (isErr ? 'err' : 'ok')}`;
    const badgeTxt = isRunning
      ? fmtDuration(Date.now() - (task.startedAt || Date.now()))
      : (task.status === 'cancelled'
          ? 'stopped'
          : (task.status === 'timeout'
              ? 'timeout'
              : (task.exitCode != null ? `exit ${task.exitCode} · ${fmtDuration(task.durationMs)}` : fmtDuration(task.durationMs))));
    if (badgeEl.textContent !== badgeTxt) badgeEl.textContent = badgeTxt;

    const sendBtn = card.querySelector('.task-send-chat');
    if (sendBtn) {
      const canSend = !isRunning && Boolean(task.output);
      sendBtn.classList.toggle('hidden', !canSend);
      sendBtn.classList.toggle('fail', isErr);
    }

    const killBtn = card.querySelector('.task-kill-btn');
    killBtn.classList.toggle('hidden', !(isRunning && task.canCancel));

    const cwdEl = card.querySelector('.task-cwd');
    cwdEl.classList.toggle('hidden', !task.cwd);
    if (task.cwd && cwdEl.textContent !== task.cwd) cwdEl.textContent = task.cwd;

    const termEl = card.querySelector('.task-terminal');
    const outText = task.output || (isRunning ? 'Running...' : '(no output)');
    if (termEl.dataset.len !== String(outText.length) || termEl.textContent !== outText) {
      const wasNear = (termEl.scrollHeight - termEl.scrollTop - termEl.clientHeight) < 36;
      termEl.textContent = outText;
      termEl.dataset.len = String(outText.length);
      if (wasNear && isRunning) termEl.scrollTop = termEl.scrollHeight;
    }
  }

  function renderActivityTasksList() {
    const list = $('activity-tasks-list');
    const sumEl = $('activity-tasks-summary');
    const badgeEl = $('activity-count-badge');
    if (!list || !sumEl || !badgeEl) return;

    const runningCount = state.activityTasks.filter((t) => t.status === 'running').length;
    sumEl.textContent = runningCount > 0
      ? `${runningCount} running · ${state.activityTasks.length} total`
      : String(state.activityTasks.length);
    badgeEl.textContent = runningCount > 0
      ? `${runningCount} running`
      : (state.agentRun.active ? 'Agent active' : 'Idle');

    if (!state.activityTasks.length) {
      list.innerHTML = `<div class="list-item-sub" style="padding:4px 2px">No tasks run yet in this session.</div>`;
      return;
    }

    const emptyMsg = list.querySelector('.list-item-sub');
    if (emptyMsg && !emptyMsg.closest('.task-card')) list.innerHTML = '';

    const existing = new Map();
    for (const ch of Array.from(list.children)) {
      if (ch.dataset.taskId) existing.set(ch.dataset.taskId, ch);
    }

    const wanted = new Set();
    for (let i = 0; i < state.activityTasks.length; i++) {
      const task = state.activityTasks[i];
      wanted.add(task.id);
      let card = existing.get(task.id);
      if (!card) card = createTaskCardElement(task);
      syncTaskCardElement(card, task);
      if (list.children[i] !== card) {
        list.insertBefore(card, list.children[i] || null);
      }
    }
    for (const ch of Array.from(list.children)) {
      if (!wanted.has(ch.dataset.taskId)) ch.remove();
    }
  }

  function renderActivitySidebar() {
    renderActivityTopButton();
    renderActivityAgentCard();
    renderActivityTasksList();
    renderActivityFiles();
  }

  function pushActivityTask(task) {
    const idx = state.activityTasks.findIndex((t) => t.id === task.id);
    if (idx >= 0) {
      Object.assign(state.activityTasks[idx], task);
    } else {
      state.activityTasks.unshift(task);
      if (state.activityTasks.length > 40) state.activityTasks.length = 40;
    }
  }

  function handleTaskEvent(data) {
    if (!data || !data.taskId) return;
    if (data.kind === 'started') {
      pushActivityTask({
        id: data.taskId,
        kind: 'shell',
        tool: data.tool || 'shell__run_command',
        title: data.title || data.command || 'Shell command',
        cwd: data.cwd || '',
        status: 'running',
        output: '',
        startedAt: data.startedAt || Date.now(),
        durationMs: 0,
        exitCode: null,
        canCancel: true
      });
      state.activityTaskOpen.set(data.taskId, true);
      renderActivitySidebar();
      syncActivityTicker();
      return;
    }

    if (data.kind === 'output') {
      const task = state.activityTasks.find((t) => t.id === data.taskId);
      if (!task || !data.chunk) return;
      const chunk = data.stream === 'stderr' ? `[stderr] ${data.chunk}` : data.chunk;
      task.output += chunk;
      if (task.output.length > 16000) {
        task.output = '...\n' + task.output.slice(-14000);
      }
      const termEl = document.querySelector(`#activity-tasks-list .task-card[data-task-id="${CSS.escape(task.id)}"] .task-terminal`);
      if (termEl) {
        const wasNear = (termEl.scrollHeight - termEl.scrollTop - termEl.clientHeight) < 36;
        termEl.textContent = task.output;
        termEl.dataset.len = String(task.output.length);
        if (wasNear) termEl.scrollTop = termEl.scrollHeight;
      }
      return;
    }

    if (data.kind === 'finished') {
      const task = state.activityTasks.find((t) => t.id === data.taskId);
      if (task) {
        task.status = data.cancelled
          ? 'cancelled'
          : (data.timedOut ? 'timeout' : (data.isError ? 'error' : 'done'));
        task.exitCode = data.exitCode;
        task.durationMs = data.durationMs || (Date.now() - (task.startedAt || Date.now()));
        task.canCancel = false;
      }
      renderActivitySidebar();
      syncActivityTicker();
    }
  }

  const REDUNDANT_MCP_TOOLS = new Set([
    'filesystem__read_file',
    'filesystem__read_media_file',
    'filesystem__list_directory_with_sizes',
    'filesystem__directory_tree',
    'filesystem__copy_file',
    'filesystem__append_file'
  ]);

  function getEnabledTools() {
    if (!state.studioSettings?.toolsEnabled) return [];
    const out = [];
    for (const srv of state.mcpServers) {
      if (srv.enabled && srv.state === 'ready' && Array.isArray(srv.tools)) {
        for (const t of srv.tools) {
          if (!REDUNDANT_MCP_TOOLS.has(t.qualifiedName)) out.push(t);
        }
      }
    }
    return out;
  }

  function formatCtxShort(ctx) {
    const val = Math.max(4096, parseInt(ctx, 10) || 65536);
    if (val >= 1048576) {
      const m = val / 1048576;
      return `${Number.isInteger(m) ? m : m.toFixed(1)}M`;
    }
    return `${Math.round(val / 1024)}K`;
  }

  function formatCtxLabel(ctx) {
    const val = Math.max(4096, parseInt(ctx, 10) || 65536);
    return `${formatCtxShort(val)} (${val.toLocaleString()} tok)`;
  }

  function syncPresetCtxLabel(val) {
    const n = Math.max(4096, parseInt(val, 10) || 65536);
    const lbl = $('p-ctx-label');
    if (lbl) lbl.textContent = formatCtxLabel(n);
    document.querySelectorAll('.chip-xs[data-ctx-snap]').forEach((btn) => {
      btn.classList.toggle('active', parseInt(btn.dataset.ctxSnap, 10) === n);
    });
  }

  function syncDrawerCtxSlider() {
    const ctx = activePreset()?.ctx || 65536;
    const slider = $('drawer-ctx-slider');
    const lbl = $('drawer-ctx-label');
    if (slider) slider.value = String(ctx);
    if (lbl) lbl.textContent = formatCtxShort(ctx);
    document.querySelectorAll('.chip-xs[data-drawer-ctx-snap]').forEach((btn) => {
      btn.classList.toggle('active', parseInt(btn.dataset.drawerCtxSnap, 10) === ctx);
    });
  }

  function resolveThinkingBudget(preset, effort) {
    if (!effort || effort === 'off') return 0;
    const custom = parseInt(preset?.thinkingBudget, 10);
    if (Number.isFinite(custom) && custom > 0) return custom;
    switch (String(effort).toLowerCase()) {
      case 'low': return 512;
      case 'medium': return 1536;
      case 'high': return 2560;
      case 'xhigh': return 6144;
      default: return 1536;
    }
  }

  function renderMcpControls() {
    const tools = getEnabledTools();
    const btn = $('btn-open-mcp');
    const cbtn = $('composer-tools-badge');
    const on = Boolean(state.studioSettings?.toolsEnabled);
    btn.textContent = on ? `Tools ON (${tools.length})` : 'Tools OFF';
    btn.classList.toggle('btn-tools-on', on);
    if (cbtn) {
      cbtn.textContent = on ? `⚡ ${tools.length} Tools` : '⚡ Tools Off';
      cbtn.classList.toggle('on', on);
    }

    $('chk-tools-enabled').checked = on;
    $('chk-auto-approve').checked = state.studioSettings?.autoApproveTools !== false;
    $('chk-auto-compact').checked = state.studioSettings?.autoCompact !== false;
    const vbChk = $('chk-verify-builds');
    if (vbChk) vbChk.checked = Boolean(state.studioSettings?.verifyBuilds);
    $('num-compact-pct').value = state.studioSettings?.autoCompactThresholdPct || 72;
    const maxRoundsVal = Math.max(0, Number(state.studioSettings?.maxAgentRounds ?? 50));
    if ($('num-max-rounds')) $('num-max-rounds').value = maxRoundsVal;
    if ($('max-rounds-badge')) $('max-rounds-badge').textContent = maxRoundsVal === 0 ? '∞ Unlimited' : `${maxRoundsVal} rounds`;
    document.querySelectorAll('[data-max-rounds]').forEach((chip) => {
      chip.classList.toggle('active', Number(chip.dataset.maxRounds) === maxRoundsVal);
    });
    syncDrawerCtxSlider();
    renderComposerBadges();
    renderSkillsList();

    const roots = [state.defaultWorkspaceDir, ...state.projects.map((p) => p.folderPath)].filter(Boolean);
    $('mcp-roots-info').textContent = roots.join(' | ') || 'None';

    const disabledSet = new Set((state.studioSettings?.disabledMcpServers || []).map((x) => x.toLowerCase()));
    const list = $('mcp-servers-list');
    if (!state.mcpServers.length) {
      list.innerHTML = `<div class="list-item-sub">No MCP servers configured.</div>`;
      return;
    }

    list.innerHTML = state.mcpServers
      .map((srv) => {
        const enabled = !disabledSet.has(srv.name.toLowerCase());
        const dotCls = srv.state === 'ready' ? 'dot-running' : (srv.state === 'error' ? 'dot-error' : 'dot-stopped');
        const visibleTools = (srv.tools || []).filter((t) => !REDUNDANT_MCP_TOOLS.has(t.qualifiedName));
        const tags = visibleTools.map((t) => `<span class="mcp-tool-tag">${escapeHtml(t.toolName)}</span>`).join('');
        const err = srv.error ? `<div class="list-item-sub" style="color:#fca5a5;margin-top:4px">${escapeHtml(srv.error)}</div>` : '';
        return (
          `<div class="mcp-server-card">` +
            `<div class="mcp-server-head">` +
              `<div class="status-pill"><span class="dot ${dotCls}"></span><span>${escapeHtml(srv.name)}</span>` +
              `<span class="list-item-sub">(${visibleTools.length} tools · ${escapeHtml(srv.state)})</span></div>` +
              `<input type="checkbox" class="toggle-chk mcp-srv-toggle" data-srv="${escapeHtml(srv.name)}" ${enabled ? 'checked' : ''} />` +
            `</div>` +
            err +
            (tags ? `<div class="mcp-tools-tags">${tags}</div>` : '') +
          `</div>`
        );
      })
      .join('');
  }

  function computeActiveChars(chat) {
    if (!chat) return 0;
    let chars = (chat.compactedSummary || '').length;
    const startIdx = chat.compactedCount || 0;
    const lastIdx = chat.messages.length - 1;
    for (let i = startIdx; i < chat.messages.length; i++) {
      const m = chat.messages[i];
      if (m.isCompactNotice) continue;
      const isCurrentTurn = (i === lastIdx);
      chars += (m._fullText || m.content || '').length;
      if (Array.isArray(m.steps)) {
        if (isCurrentTurn) {
          for (const st of m.steps) {
            if (st.compacted) continue;
            if (st.type === 'tool') {
              chars += (st.arguments || '').length + Math.min(8000, (st.result || '').length);
            } else if (st.type === 'thought') {
              chars += Math.min(2400, (st.text || '').length);
            } else if (st.type === 'text') {
              chars += (st.text || '').length;
            }
          }
        } else {
          let hasText = false;
          for (const st of m.steps) {
            if (st.compacted) continue;
            if (st.type === 'text' && st.text) {
              chars += st.text.length;
              hasText = true;
            }
          }
          if (!hasText && !m.content && m.steps.some((s) => !s.compacted && s.type === 'tool')) {
            chars += 220;
          }
        }
      } else if (Array.isArray(m.toolCalls) && isCurrentTurn) {
        for (const tc of m.toolCalls) {
          chars += (tc.arguments || '').length + Math.min(8000, (tc.result || '').length);
        }
      }
    }
    return chars;
  }

  function estimateChatTokens(chat) {
    if (!chat) return 0;
    const activeChars = computeActiveChars(chat);
    const toolOverhead = getEnabledTools().length * 95;
    const charEst = Math.round(activeChars / 3.5) + toolOverhead;
    if (chat.lastTotalTokens && chat.lastTotalTokens > 0) {
      if (chat._charsAtLastUsage == null) {
        chat._charsAtLastUsage = activeChars;
      }
      const deltaChars = Math.max(0, activeChars - chat._charsAtLastUsage);
      const usageEst = chat.lastTotalTokens + Math.round(deltaChars / 3.5);
      return Math.max(usageEst, charEst);
    }
    return charEst;
  }

  function renderCompactionBanner() {
    const c = state.compaction;
    const banner = $('compact-progress-banner');
    if (banner) {
      const show = c.active || c.done;
      banner.classList.toggle('hidden', !show);
      banner.classList.toggle('done', Boolean(c.done));
      if (show) {
        const iconEl = $('compact-banner-icon');
        if (c.done) {
          iconEl.innerHTML = '✓';
          iconEl.dataset.mode = 'done';
        } else if (iconEl.dataset.mode !== 'spin') {
          iconEl.innerHTML = strataWaveHtml('sm');
          iconEl.dataset.mode = 'spin';
        }
        $('compact-banner-title').textContent = c.stage || 'Compacting context...';
        $('compact-banner-detail').textContent = c.detail ? `· ${c.detail}` : '';
        const pct = Math.max(0, Math.min(100, Math.round(c.pct || 0)));
        $('compact-banner-pct').textContent = `${pct}%`;
        $('compact-progress-fill').style.width = `${pct}%`;
        const elapsedSec = c.startedAt ? ((performance.now() - c.startedAt) / 1000).toFixed(1) : '0.0';
        $('compact-banner-elapsed').textContent = `${elapsedSec}s`;
        const prevEl = $('compact-banner-preview');
        prevEl.classList.toggle('hidden', !c.preview);
        if (c.preview) prevEl.textContent = c.preview;
      }
    }

    const compactBtn = $('btn-compact-now');
    if (compactBtn) {
      compactBtn.disabled = Boolean(c.active);
      compactBtn.textContent = c.active ? `${Math.round(c.pct)}%` : 'Compact';
    }
  }

  function setCompactionProgress(patch, activeAssistantMsg = null) {
    Object.assign(state.compaction, patch);
    renderCompactionBanner();
    if (activeAssistantMsg && state.compaction.active) {
      const pct = Math.max(0, Math.min(100, Math.round(state.compaction.pct || 0)));
      activeAssistantMsg._focus = `Compacting context ${pct}% · ${state.compaction.stage || ''}`.trim();
      scheduleActiveTurnRender(activeAssistantMsg);
    }
  }

  function getLatestCompactInfo(chat) {
    if (!chat || !Array.isArray(chat.messages)) return null;
    for (let i = chat.messages.length - 1; i >= 0; i--) {
      const m = chat.messages[i];
      if (m.isCompactNotice && m.compactInfo) return m.compactInfo;
      if (Array.isArray(m.steps)) {
        for (let s = m.steps.length - 1; s >= 0; s--) {
          if (m.steps[s].type === 'compact' && m.steps[s].compactInfo) return m.steps[s].compactInfo;
        }
      }
    }
    return null;
  }

  function countChatRollovers(chat) {
    if (!chat || !Array.isArray(chat.messages)) return 0;
    let count = 0;
    for (const m of chat.messages) {
      if (m.isCompactNotice) count++;
      if (Array.isArray(m.steps)) {
        for (const st of m.steps) {
          if (st.type === 'compact') count++;
        }
      }
    }
    return count;
  }

  function renderContextMeter() {
    const p = activePreset();
    const ctx = p?.ctx || 65536;
    const chat = activeChat();
    const tokens = estimateChatTokens(chat);
    const pct = Math.min(100, Math.round((tokens / ctx) * 100));
    const triggerPct = state.studioSettings?.autoCompactThresholdPct || 72;
    const autoOn = state.studioSettings?.autoCompact !== false;
    const triggerTok = Math.floor(ctx * (triggerPct / 100));

    const pill = $('ctx-pill');
    const bar = $('ctx-bar');
    const tokLabel = fmtK(tokens);
    pill.textContent = `${tokLabel} / ${formatCtxShort(ctx)} · ${pct}%`;
    bar.style.width = `${pct}%`;
    pill.classList.remove('warn', 'hot');
    bar.classList.remove('warn', 'hot');
    if (pct >= 80) { pill.classList.add('hot'); bar.classList.add('hot'); }
    else if (pct >= 65) { pill.classList.add('warn'); bar.classList.add('warn'); }

    const mark = $('ctx-threshold-mark');
    if (mark) {
      mark.classList.toggle('hidden', !autoOn);
      mark.style.left = `${Math.max(5, Math.min(98, triggerPct))}%`;
    }

    const rollovers = countChatRollovers(chat);
    const group = $('ctx-group');
    if (group) {
      const autoNote = autoOn ? `Auto-compact triggers at ${triggerPct}% (${fmtK(triggerTok)} tok)` : 'Auto-compact OFF';
      group.title = `Context: ${tokens.toLocaleString()} / ${ctx.toLocaleString()} tok (${pct}%) · ${autoNote} · Rollovers: ${rollovers}`;
    }

    const pctBadge = $('mcp-compact-pct-badge');
    const infoEl = $('mcp-compact-info');
    const previewEl = $('mcp-compact-summary-preview');
    if (pctBadge && infoEl && previewEl) {
      pctBadge.textContent = autoOn ? `${pct}% of ${triggerPct}% trigger` : `${pct}% · auto off`;
      const lastInfo = getLatestCompactInfo(chat);
      const parts = [
        `Active context: ${fmtK(tokens)} / ${formatCtxShort(ctx)} tok (${pct}%)`,
        autoOn ? `Trigger: ${triggerPct}% (${fmtK(triggerTok)} tok)` : 'Auto-compact: Disabled',
        `Rollovers in chat: ${rollovers}`
      ];
      if (lastInfo) {
        parts.push(`Last compaction: ${fmtK(lastInfo.preTokens)} → ${fmtK(lastInfo.postTokens)} tok (−${lastInfo.savedPct}%) in ${lastInfo.durationSec}s`);
      }
      infoEl.textContent = parts.join(' · ');
      const hasSummary = Boolean(chat?.compactedSummary);
      previewEl.classList.toggle('hidden', !hasSummary);
      if (hasSummary) previewEl.textContent = chat.compactedSummary;
    }
  }

  function renderEngineStatus() {
    const st = state.engineStatus || {};
    const dot = $('engine-dot');
    dot.className = 'dot';
    const banner = $('engine-banner');
    banner.classList.add('hidden');
    banner.classList.remove('error', 'loading');

    const backendTag = st.engineBackend === 'llamacpp' ? 'llama.cpp' : 'RustingStrata';
    if (st.state === 'running') {
      dot.classList.add('dot-running');
      $('engine-state-text').textContent = `Ready · ${backendTag}`;
    } else if (st.state === 'starting') {
      dot.classList.add('dot-starting');
      const useTime = state.studioSettings?.progressDisplayMode === 'time';
      const elapsedSec = engineLoadStartedAt > 0 ? ((performance.now() - engineLoadStartedAt) / 1000).toFixed(1) : '0.5';
      $('engine-state-text').textContent = useTime ? `Loading (${elapsedSec}s)` : `Loading (${backendTag})…`;
      banner.textContent = useTime
        ? `Loading ${st.activeModelName || 'model'} on ${backendTag} (${elapsedSec}s)…`
        : `Loading ${st.activeModelName || 'model'} on ${backendTag}…`;
      banner.classList.add('loading');
      banner.classList.remove('hidden');
    } else if (st.state === 'error') {
      dot.classList.add('dot-error');
      $('engine-state-text').textContent = 'Engine Error';
      banner.textContent = st.error || 'Engine failed to start. Check Logs.';
      banner.classList.add('error');
      banner.classList.remove('hidden');
    } else {
      dot.classList.add('dot-stopped');
      $('engine-state-text').textContent = 'Ejected';
    }

    const p = activePreset();
    const mName = st.state === 'stopped'
      ? 'No model loaded (Ejected)'
      : (st.activeModelName || (p?.modelPath ? p.modelPath.split(/[\\/]/).pop() : 'No model'));
    $('active-model-badge').textContent = mName;
    if (p) {
      const hwText = `${formatCtxShort(p.ctx)} · ${p.kv.toUpperCase()} · ${p.threads}t`;
      $('active-hw-badge').textContent = hwText;
      const minPVal = p.minP ?? 0.05;
      const repVal = p.repeatPenalty ?? 1.05;
      $('sampler-summary-pill').textContent = `T ${p.temperature} · minP ${minPVal}`;
      $('sampler-summary-pill').title = `Temp ${p.temperature} · TopP ${p.topP} · TopK ${p.topK} · MinP ${minPVal} · Repeat ${repVal}`;
      const emptyPill = $('empty-model-pill');
      if (emptyPill) emptyPill.textContent = `${mName} · ${formatCtxShort(p.ctx)} Context · ${p.kv.toUpperCase()} · CUDA`;
    }
    renderContextMeter();
  }

  function renderLoopModeButton() {
    const btn = $('btn-toggle-loops');
    if (!btn) return;
    const tidy = state.loopsDefaultCollapsed;
    btn.textContent = tidy ? 'Loops: Tidy' : 'Loops: Open';
    btn.classList.toggle('btn-loops-tidy', tidy);
  }

  function formatModelDisplayName(pathOrName) {
    const base = String(pathOrName || '').split(/[\\/]/).pop() || '';
    return base
      .replace(/\.gguf$/i, '')
      .replace(/-\d{5}-of-\d{5}$/i, '');
  }

  function renderPresetsSidebar() {
    const sel = $('sidebar-preset-select');
    const p = activePreset();
    const curModelPath = (p?.modelPath || '').trim();
    const models = Array.isArray(state.models) ? state.models : [];
    const options = [];

    const hasCurrentInModels = curModelPath && models.some((m) => (m.path || '').toLowerCase() === curModelPath.toLowerCase());
    if (curModelPath && !hasCurrentInModels) {
      options.push(`<option value="${escapeHtml(curModelPath)}">${escapeHtml(formatModelDisplayName(curModelPath))}</option>`);
    }
    for (const m of models) {
      const label = formatModelDisplayName(m.name || m.path);
      const gb = m.sizeBytes > 0 ? ` · ${(m.sizeBytes / (1024 * 1024 * 1024)).toFixed(1)} GB` : '';
      const vis = m.hasMmproj ? ' + Vision' : '';
      options.push(`<option value="${escapeHtml(m.path)}">${escapeHtml(`${label}${gb}${vis}`)}</option>`);
    }
    if (!options.length) {
      options.push(`<option value="">No local model selected</option>`);
    }
    options.push(`<option value="__explore__">+ Browse / Download Models…</option>`);

    sel.innerHTML = options.join('');
    if (curModelPath) sel.value = curModelPath;
    else if (!models.length) sel.value = '';
    sel.title = curModelPath
      ? `Model: ${formatModelDisplayName(curModelPath)} (Preset: ${p?.name || 'Active'})`
      : 'Select a local GGUF model';

    if (p) {
      $('empty-preset-desc').textContent = p.description || `${p.name} — ready for local autonomous inference.`;
      document.querySelectorAll('.effort-pill').forEach((btn) => {
        btn.classList.toggle('active', btn.dataset.effort === p.reasoningEffort);
      });
    }
    syncDrawerCtxSlider();
    renderEngineStatus();
  }

  function renderProjects() {
    const list = $('projects-list');
    if (!state.projects.length) {
      list.innerHTML = `<div class="list-item-sub" style="padding:4px 6px">No projects yet (using ~\\StrataWorkspace)</div>`;
    } else {
      list.innerHTML = state.projects
        .map((proj) => {
          const isActive = state.filterProjectId === proj.id;
          const count = state.chats.filter((c) => c.projectId === proj.id).length;
          return (
            `<div class="list-item ${isActive ? 'active' : ''}" data-proj="${escapeHtml(proj.id)}">` +
              `<div style="min-width:0"><div class="list-item-title">📁 ${escapeHtml(proj.name)}</div>` +
              `<div class="list-item-sub">${count} chat${count === 1 ? '' : 's'}</div></div>` +
              `<button class="list-item-del" data-del-proj="${escapeHtml(proj.id)}" title="Delete project">✕</button>` +
            `</div>`
          );
        })
        .join('');
    }

    const activeProj = state.projects.find((p) => p.id === state.filterProjectId);
    const panel = $('project-files-panel');
    if (activeProj) {
      panel.classList.remove('hidden');
      $('project-files-title').textContent = activeProj.name.toUpperCase();
      refreshProjectFiles(activeProj.folderPath);
    } else {
      panel.classList.add('hidden');
    }
    renderMcpControls();
  }

  async function refreshProjectFiles(folderPath) {
    try {
      const files = await rpc('listProjectFiles', { folderPath });
      const list = $('project-files-list');
      if (!files.length) {
        list.innerHTML = `<div class="list-item-sub" style="padding:3px 4px">Empty folder</div>`;
        return;
      }
      list.innerHTML = files
        .map((f) =>
          `<div class="file-row" data-fullpath="${escapeHtml(f.fullPath)}" title="Click to preview ${escapeHtml(f.relativePath)}">` +
            `<span class="file-row-name">${escapeHtml(f.relativePath)}</span>` +
            `<button type="button" class="file-row-attach" data-attach-file="${escapeHtml(f.fullPath)}" title="Attach ${escapeHtml(f.relativePath)} to chat">+</button>` +
          `</div>`
        )
        .join('');
    } catch (err) {
      $('project-files-list').innerHTML = `<div class="list-item-sub">${escapeHtml(err.message)}</div>`;
    }
  }

  function renderChats() {
    const q = $('chat-search').value.trim().toLowerCase();
    const filtered = state.chats
      .filter((c) => (!state.filterProjectId || c.projectId === state.filterProjectId))
      .filter((c) => !q || c.title.toLowerCase().includes(q))
      .sort((a, b) => (b.updatedAt || 0) - (a.updatedAt || 0));

    $('btn-clear-project-filter').classList.toggle('hidden', !state.filterProjectId);
    if ($('btn-new-project-chat')) {
      $('btn-new-project-chat').classList.toggle('hidden', !state.filterProjectId);
    }
    $('chats-section-label').textContent = state.filterProjectId ? 'PROJECT CHATS' : 'CONVERSATIONS';

    const cur = activeChat();
    $('topbar-chat-title').textContent = cur?.title || 'New Conversation';
    const scopeEl = $('topbar-chat-scope');
    if (scopeEl) {
      const curProj = cur?.projectId ? state.projects.find((p) => p.id === cur.projectId) : null;
      if (curProj) {
        scopeEl.textContent = `📁 ${curProj.name}`;
        scopeEl.classList.add('in-project');
        scopeEl.title = `Saved in project folder: ${curProj.folderPath}\\.strata\\chats\\${cur?.id || ''}.json`;
      } else {
        scopeEl.textContent = '🗂 Scratch';
        scopeEl.classList.remove('in-project');
        scopeEl.title = `Saved in harness scratch folder: ~/StrataWorkspace/.strata/chats/${cur?.id || ''}.json`;
      }
    }

    const list = $('chats-list');
    if (!filtered.length) {
      list.innerHTML = `<div class="list-item-sub" style="padding:6px">No conversations yet.</div>`;
      return;
    }

    list.innerHTML = filtered
      .map((c) => {
        const active = c.id === state.activeChatId ? 'active' : '';
        const proj = c.projectId ? state.projects.find((p) => p.id === c.projectId) : null;
        const scopeLabel = proj ? `📁 ${proj.name}` : '🗂 Scratch';
        return (
          `<div class="list-item ${active}" data-chat="${escapeHtml(c.id)}">` +
            `<div class="chat-item-main">` +
              `<div class="list-item-title">${escapeHtml(c.title || 'New Chat')}</div>` +
              `<div class="chat-scope-tag">${escapeHtml(scopeLabel)}</div>` +
            `</div>` +
            `<button class="list-item-del" data-del-chat="${escapeHtml(c.id)}" title="Delete chat">✕</button>` +
          `</div>`
        );
      })
      .join('');
  }

  function formatToolArgPreview(argsStr) {
    try {
      const obj = JSON.parse(argsStr || '{}');
      const vals = Object.entries(obj).map(([k, v]) => `${k}=${typeof v === 'string' ? v : JSON.stringify(v)}`);
      return vals.join(' ').slice(0, 72);
    } catch {
      return (argsStr || '').slice(0, 72);
    }
  }

  let progScrollTimer = null;
  function updateScrollBottomButton() {
    const btn = $('btn-scroll-bottom');
    const vp = $('messages-viewport');
    if (!btn || !vp) return;
    const dist = vp.scrollHeight - vp.scrollTop - vp.clientHeight;
    btn.classList.toggle('hidden', state.autoFollow || dist <= 100);
  }

  function scrollViewportToBottom(smooth = false) {
    const vp = $('messages-viewport');
    if (!vp) return;
    clearTimeout(progScrollTimer);
    state.isProgrammaticScroll = true;
    if (smooth) {
      vp.scrollTo({ top: vp.scrollHeight, behavior: 'smooth' });
      progScrollTimer = setTimeout(() => {
        state.isProgrammaticScroll = false;
        updateScrollBottomButton();
      }, 260);
    } else {
      vp.scrollTop = vp.scrollHeight;
      requestAnimationFrame(() => {
        state.isProgrammaticScroll = false;
        updateScrollBottomButton();
      });
    }
  }

  function getNormalizedSteps(m) {
    if (Array.isArray(m.steps)) return m.steps;
    if (!m._normSteps) {
      const arr = [];
      if (m.reasoning) arr.push({ type: 'thought', text: m.reasoning });
      if (Array.isArray(m.toolCalls)) {
        for (const tc of m.toolCalls) arr.push({ type: 'tool', ...tc });
      }
      m._normSteps = arr;
    }
    return m._normSteps;
  }

  function getTurnMsgKey(m, msgIdx) {
    return m.id || `m-${msgIdx}`;
  }

  function computeTurnLoopOpen(m, msgIdx) {
    const key = getTurnMsgKey(m, msgIdx);
    return state.turnLoopOpen.has(key) ? state.turnLoopOpen.get(key) : !state.loopsDefaultCollapsed;
  }

  function computeStepOpen(step, msgKey, m, steps) {
    const uid = getStepUid(step);
    const stepKey = `${msgKey}:${uid}`;
    if (state.stepOpen.has(stepKey)) return state.stepOpen.get(stepKey);
    if (step.status === 'pending_approval') return true;
    if (step.type === 'thought') {
      if (step._streaming) return true;
      const isActive = state.isStreaming && m === state.activeAssistantMsg;
      if (isActive && !m.content) {
        for (let i = steps.length - 1; i >= 0; i--) {
          if (steps[i].type === 'thought') return steps[i] === step;
        }
      }
    }
    return false;
  }

  function syncCompactCardElement(el, cardKey, label, info) {
    if (!el.dataset.inited) {
      el.dataset.inited = '1';
      el.innerHTML =
        `<button type="button" class="compact-card-head" data-toggle-compact="">` +
          `<span class="compact-card-left">` +
            `<span>⚡</span>` +
            `<span class="compact-card-title"></span>` +
          `</span>` +
          `<span class="compact-card-right">` +
            `<span class="compact-card-badge hidden tabular"></span>` +
            `<span class="compact-card-chevron">${CHEV_SVG}</span>` +
          `</span>` +
        `</button>` +
        `<div class="compact-card-collapse">` +
          `<div class="compact-card-collapse-inner">` +
            `<div class="compact-card-body">` +
              `<div class="compact-stats-row tabular"></div>` +
              `<pre class="compact-summary-text"></pre>` +
            `</div>` +
          `</div>` +
        `</div>`;
    }

    const isOpen = Boolean(state.compactCardOpen.get(cardKey));
    el.classList.toggle('open', isOpen);
    const head = el.querySelector('.compact-card-head');
    if (head.dataset.toggleCompact !== cardKey) head.dataset.toggleCompact = cardKey;

    const titleEl = head.querySelector('.compact-card-title');
    const titleTxt = label || 'Context rolled over · continuing cleanly';
    if (titleEl.textContent !== titleTxt) titleEl.textContent = titleTxt;

    const badgeEl = head.querySelector('.compact-card-badge');
    const badgeTxt = info && info.savedPct != null
      ? `−${info.savedPct}% · ${fmtK(info.preTokens)} → ${fmtK(info.postTokens)}`
      : '';
    badgeEl.classList.toggle('hidden', !badgeTxt);
    if (badgeTxt && badgeEl.textContent !== badgeTxt) badgeEl.textContent = badgeTxt;

    const statsEl = el.querySelector('.compact-stats-row');
    const statsParts = [];
    if (info) {
      if (info.savedPct != null) statsParts.push(`Saved: ${info.savedPct}% (${fmtK(info.savedTokens)} tok)`);
      if (info.itemsCount) statsParts.push(`Compacted: ${info.itemsCount} ${info.mode === 'messages' ? 'msgs' : 'steps'}`);
      if (info.summaryWords) statsParts.push(`Handoff: ${info.summaryWords} words`);
      if (info.durationSec != null) statsParts.push(`Time: ${info.durationSec}s`);
    } else {
      statsParts.push('Rollover handoff injected into active context');
    }
    const statsTxt = statsParts.join(' · ');
    if (statsEl.textContent !== statsTxt) statsEl.textContent = statsTxt;

    const summaryEl = el.querySelector('.compact-summary-text');
    const summaryTxt = info?.summary || activeChat()?.compactedSummary || 'Summary unavailable for older rollover entry.';
    if (summaryEl.textContent !== summaryTxt) summaryEl.textContent = summaryTxt;
  }

  function createStepElement(step, msgKey) {
    const uid = getStepUid(step);
    if (step.type === 'compact') {
      const el = document.createElement('div');
      el.className = 'compact-card';
      el.dataset.stepUid = uid;
      el.dataset.stepType = 'compact';
      return el;
    }
    if (step.type === 'checkpoint') {
      const el = document.createElement('div');
      el.className = 'checkpoint-card';
      el.dataset.stepUid = uid;
      el.dataset.stepType = 'checkpoint';
      return el;
    }
    if (step.type === 'text') {
      const el = document.createElement('div');
      el.className = 'turn-prose';
      el.dataset.stepUid = uid;
      return el;
    }

    const row = document.createElement('div');
    row.className = 'step-row';
    row.dataset.stepUid = uid;
    row.dataset.stepType = step.type;
    const stepKey = `${msgKey}:${uid}`;

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'step-summary';
    btn.dataset.toggleStep = stepKey;

    const left = document.createElement('span');
    left.className = 'step-left';
    const icon = document.createElement('span');
    icon.className = step.type === 'thought' ? 'step-icon think' : 'step-icon wait';
    const label = document.createElement('span');
    label.className = 'step-label';
    const preview = document.createElement('span');
    preview.className = step.type === 'thought' ? 'step-preview' : 'step-arg-preview';
    left.append(icon, label, preview);

    const right = document.createElement('span');
    right.className = 'step-right';
    const meta = document.createElement('span');
    meta.className = 'step-meta';
    const chev = document.createElement('span');
    chev.className = 'step-chevron';
    chev.innerHTML = CHEV_SVG;
    right.append(meta, chev);

    btn.append(left, right);
    row.appendChild(btn);

    if (step.type === 'tool') {
      const appSlot = document.createElement('div');
      appSlot.className = 'step-approval-slot';
      row.appendChild(appSlot);
    }

    const collapse = document.createElement('div');
    collapse.className = 'step-collapse';
    const inner = document.createElement('div');
    inner.className = 'step-collapse-inner';
    const body = document.createElement('div');
    body.className = step.type === 'thought' ? 'step-body step-thought-body' : 'step-body';
    inner.appendChild(body);
    collapse.appendChild(inner);
    row.appendChild(collapse);

    return row;
  }

  function syncStepElement(el, step, msgKey, m, steps) {
    const uid = getStepUid(step);
    if (step.type === 'compact') {
      syncCompactCardElement(el, `${msgKey}:${uid}`, step.label, step.compactInfo);
      return;
    }
    if (step.type === 'checkpoint') {
      const st = step.status || 'ok';
      const icon = st === 'ok' ? '✓' : (st === 'paused' ? '⏸' : '🧭');
      const cpKey = `${st}|${step.label || ''}|${step.detail || ''}`;
      if (el.dataset.cpKey !== cpKey) {
        el.dataset.cpKey = cpKey;
        el.className = `checkpoint-card ${st}`;
        el.innerHTML =
          `<span class="checkpoint-icon">${icon}</span>` +
          `<div class="checkpoint-body">` +
            `<div class="checkpoint-title">${escapeHtml(step.label || 'On-track check')}</div>` +
            (step.detail ? `<div class="checkpoint-detail">${escapeHtml(step.detail)}</div>` : '') +
          `</div>`;
      }
      return;
    }
    if (step.type === 'text') {
      const txt = step.text || '';
      el.classList.toggle('hidden', !txt);
      if (el.dataset.renderedText !== txt) {
        el.innerHTML = txt ? renderMarkdown(txt) : '';
        el.dataset.renderedText = txt;
      }
      return;
    }

    const isOpen = computeStepOpen(step, msgKey, m, steps);
    el.classList.toggle('open', isOpen);
    const btn = el.firstElementChild;
    const expectedKey = `${msgKey}:${uid}`;
    if (btn.dataset.toggleStep !== expectedKey) btn.dataset.toggleStep = expectedKey;

    const iconEl = btn.querySelector('.step-icon');
    const labelEl = btn.querySelector('.step-label');
    const previewEl = btn.querySelector('.step-arg-preview, .step-preview');
    const metaEl = btn.querySelector('.step-meta');
    const bodyEl = el.querySelector('.step-body');

    if (step.type === 'thought') {
      const text = step.text || '';
      const chars = text.length;
      const isThinkingNow = Boolean(step._streaming);
      el.classList.toggle('streaming', isThinkingNow);

      const iconMode = isThinkingNow ? 'wave' : 'star';
      if (iconEl.dataset.mode !== iconMode) {
        iconEl.className = 'step-icon think';
        iconEl.innerHTML = isThinkingNow ? strataWaveHtml('sm') : '✦';
        iconEl.dataset.mode = iconMode;
      }

      const durText = isThinkingNow
        ? `Thinking... ${step.durationSec ? step.durationSec.toFixed(1) + 's' : ''}`.trim()
        : (step.durationSec ? `Thought for ${step.durationSec.toFixed(1)}s` : `Thinking (${chars} chars)`);
      if (labelEl.textContent !== durText) labelEl.textContent = durText;

      const prevText = !isOpen && text
        ? collapseWs(isThinkingNow ? text.slice(-110) : text.slice(0, 110))
        : '';
      if (previewEl.textContent !== prevText) previewEl.textContent = prevText;

      const metaText = `${chars} chars`;
      if (metaEl.textContent !== metaText) metaEl.textContent = metaText;

      if (bodyEl.dataset.len !== String(chars)) {
        const wasNear = (bodyEl.scrollHeight - bodyEl.scrollTop - bodyEl.clientHeight) < 36;
        bodyEl.textContent = text;
        bodyEl.dataset.len = String(chars);
        if (wasNear && isThinkingNow) {
          bodyEl.scrollTop = bodyEl.scrollHeight;
        }
      }
      return;
    }

    if (step.type === 'tool') {
      const turnIsStreaming = state.isStreaming && m === state.activeAssistantMsg;
      const rawStatus = step.status || 'running';
      const status = (rawStatus === 'running' && !turnIsStreaming) ? 'interrupted' : rawStatus;
      const isErr = Boolean(step.isError) || status === 'interrupted';
      let iconMode = 'running';
      let iconCls = 'wait';
      let meta = 'running...';
      if (status === 'pending_approval') { iconMode = 'pending'; iconCls = 'wait'; meta = 'approval needed'; }
      else if (status === 'interrupted') { iconMode = 'err'; iconCls = 'err'; meta = 'interrupted'; }
      else if (status === 'denied') { iconMode = 'denied'; iconCls = 'err'; meta = 'denied'; }
      else if (status === 'done') {
        iconMode = isErr ? 'err' : 'ok';
        iconCls = isErr ? 'err' : 'ok';
        meta = isErr ? `error · ${step.durationMs || 0}ms` : `${step.durationMs || 0}ms`;
      }

      el.classList.toggle('streaming', status === 'running');
      if (iconEl.dataset.mode !== iconMode) {
        iconEl.className = `step-icon ${iconCls}`;
        if (iconMode === 'running') iconEl.innerHTML = spinnerSvg('sm tool');
        else if (iconMode === 'pending') iconEl.textContent = '?';
        else if (iconMode === 'denied' || iconMode === 'err') iconEl.textContent = '✕';
        else iconEl.textContent = '✓';
        iconEl.dataset.mode = iconMode;
      }

      const displayName = (step.name || '').replace('__', ' · ');
      if (labelEl.textContent !== displayName) labelEl.textContent = displayName;
      const argPreview = formatToolArgPreview(step.arguments);
      if (previewEl.textContent !== argPreview) previewEl.textContent = argPreview;
      if (metaEl.textContent !== meta) metaEl.textContent = meta;

      const appSlot = el.querySelector('.step-approval-slot');
      if (appSlot) {
        const appKey = status === 'pending_approval' ? `${step.id}:${displayName}` : '';
        if (appSlot.dataset.key !== appKey) {
          appSlot.dataset.key = appKey;
          appSlot.innerHTML = appKey
            ? `<div class="tool-approval-bar"><span>Allow ${escapeHtml(displayName)}?</span>` +
              `<div class="row-gap-xs">` +
              `<button class="btn btn-primary btn-xs tc-approve" data-tcid="${escapeHtml(step.id)}">Approve</button>` +
              `<button class="btn btn-danger btn-xs tc-deny" data-tcid="${escapeHtml(step.id)}">Deny</button>` +
              `</div></div>`
            : '';
        }
      }

      const resultText = step.result != null ? `\n\n--- Output ---\n${step.result}` : '';
      const fullBody = `Args: ${step.arguments || '{}'}${resultText}`;
      if (bodyEl.dataset.len !== String(fullBody.length)) {
        bodyEl.textContent = fullBody;
        bodyEl.dataset.len = String(fullBody.length);
      }
    }
  }

  function createAssistantTurnElement() {
    const turn = document.createElement('div');
    turn.className = 'assistant-turn';
    turn.innerHTML =
      `<div class="loop-capsule">` +
        `<button type="button" class="loop-capsule-head" data-toggle-loop="">` +
          `<span class="loop-head-left">` +
            `<span class="loop-indicator"></span>` +
            `<span class="loop-title"></span>` +
          `</span>` +
          `<span class="loop-head-right">` +
            `<span class="loop-tps tabular"></span>` +
            `<span class="loop-toggle-label"></span>` +
            `<span class="loop-chevron">${CHEV_SVG}</span>` +
          `</span>` +
        `</button>` +
        `<div class="loop-live-preview hidden"></div>` +
        `<div class="loop-approvals-slot"></div>` +
        `<div class="loop-collapse">` +
          `<div class="loop-collapse-inner">` +
            `<div class="loop-capsule-body"><div class="steps-stack"></div></div>` +
          `</div>` +
        `</div>` +
      `</div>` +
      `<div class="turn-rollover-slot"></div>` +
      `<div class="turn-prose-slot"></div>` +
      `<div class="turn-live-bar hidden"></div>` +
      `<div class="turn-continue-slot"></div>` +
      `<div class="turn-footer-slot"></div>`;
    return turn;
  }

  function stripLeakedToolCallMarkup(raw) {
    if (!raw) return '';
    return String(raw)
      .replace(/<tool_call\b[\s\S]*?<\/tool_call>/gi, '')
      .replace(/<tool_call\b[\s\S]*$/gi, '')
      .replace(/<function=[a-z0-9_.-]+>[\s\S]*$/gi, '')
      .replace(/<\/(?:tool_call|function|parameter)>/gi, '')
      .trimEnd();
  }

  function syncAssistantTurnDom(turnEl, m, msgIdx, isActiveStreaming) {
    turnEl.dataset.midx = String(msgIdx);
    const steps = getNormalizedSteps(m);
    const msgKey = getTurnMsgKey(m, msgIdx);
    const isLoopOpen = computeTurnLoopOpen(m, msgIdx);
    const stepCount = steps.filter((s) => s.type === 'tool' || s.type === 'thought').length;
    const toolCount = steps.filter((s) => s.type === 'tool').length;
    const compactSteps = steps.filter((s) => s.type === 'compact');
    const pendingApprovals = steps.filter((s) => s.type === 'tool' && s.status === 'pending_approval');

    const titleText = isActiveStreaming
      ? (m._focus || 'Thinking...')
      : (toolCount > 0
          ? `Processed ${stepCount} step${stepCount === 1 ? '' : 's'} (${toolCount} tool${toolCount === 1 ? '' : 's'})`
          : (stepCount > 0 ? 'Thought process' : 'Completed'));

    const proseText = stripLeakedToolCallMarkup(m.content || '');
    const capsule = turnEl.querySelector('.loop-capsule');
    const showCapsule = steps.length > 0 || (isActiveStreaming && !proseText);
    capsule.classList.toggle('hidden', !showCapsule);

    if (showCapsule) {
      capsule.classList.toggle('open', isLoopOpen);
      capsule.classList.toggle('active', isActiveStreaming);

      const headBtn = capsule.querySelector('.loop-capsule-head');
      if (headBtn.dataset.toggleLoop !== msgKey) headBtn.dataset.toggleLoop = msgKey;

      const indicator = headBtn.querySelector('.loop-indicator');
      const indMode = isActiveStreaming ? 'wave' : 'done';
      if (indicator.dataset.mode !== indMode) {
        indicator.innerHTML = isActiveStreaming
          ? '<span class="strata-wave" aria-hidden="true"><i></i><i></i><i></i><i></i></span>'
          : '<span class="loop-orb done"></span>';
        indicator.dataset.mode = indMode;
      }

      const titleEl = headBtn.querySelector('.loop-title');
      titleEl.classList.toggle('streaming', isActiveStreaming);
      if (titleEl.textContent !== titleText) titleEl.textContent = titleText;

      const tpsEl = headBtn.querySelector('.loop-tps');
      const tpsText = (m.tokensPerSec && !isActiveStreaming) ? `${m.tokensPerSec.toFixed(1)} tok/s` : '';
      if (tpsEl.textContent !== tpsText) tpsEl.textContent = tpsText;

      const toggleLabelEl = headBtn.querySelector('.loop-toggle-label');
      const rightLabel = isLoopOpen ? 'Hide' : (stepCount > 0 ? `Show (${stepCount})` : 'Show');
      if (toggleLabelEl.textContent !== rightLabel) toggleLabelEl.textContent = rightLabel;

      const livePreviewEl = capsule.querySelector('.loop-live-preview');
      let latestThoughtText = '';
      if (isActiveStreaming && !isLoopOpen) {
        for (let i = steps.length - 1; i >= 0; i--) {
          if (steps[i].type === 'thought' && steps[i].text) {
            latestThoughtText = collapseWs(steps[i].text.slice(-140));
            break;
          }
        }
      }
      livePreviewEl.classList.toggle('hidden', !latestThoughtText);
      if (latestThoughtText && livePreviewEl.textContent !== latestThoughtText) {
        livePreviewEl.textContent = latestThoughtText;
      }

      const appSlot = capsule.querySelector('.loop-approvals-slot');
      const appKey = (!isLoopOpen && pendingApprovals.length)
        ? pendingApprovals.map((pa) => pa.id).join(',')
        : '';
      if (appSlot.dataset.key !== appKey) {
        appSlot.dataset.key = appKey;
        appSlot.innerHTML = appKey
          ? pendingApprovals.map((pa) =>
              `<div class="tool-approval-bar"><span>Allow ${escapeHtml((pa.name || '').replace('__', ' · '))}?</span>` +
              `<div class="row-gap-xs">` +
              `<button class="btn btn-primary btn-xs tc-approve" data-tcid="${escapeHtml(pa.id)}">Approve</button>` +
              `<button class="btn btn-danger btn-xs tc-deny" data-tcid="${escapeHtml(pa.id)}">Deny</button>` +
              `</div></div>`
            ).join('')
          : '';
      }

      const stack = capsule.querySelector('.steps-stack');
      if (!isLoopOpen) {
        if (stack.childElementCount > 0) stack.innerHTML = '';
      } else {
        const existingByUid = new Map();
        for (const ch of Array.from(stack.children)) {
          if (ch.dataset.stepUid) existingByUid.set(ch.dataset.stepUid, ch);
        }

        const wantedUids = new Set();
        for (let si = 0; si < steps.length; si++) {
          const st = steps[si];
          const uid = getStepUid(st);
          wantedUids.add(uid);
          let el = existingByUid.get(uid);
          if (!el || (el.dataset.stepType && el.dataset.stepType !== st.type)) {
            el = createStepElement(st, msgKey);
          }
          syncStepElement(el, st, msgKey, m, steps);
          const curAtIdx = stack.children[si];
          if (curAtIdx !== el) {
            stack.insertBefore(el, curAtIdx || null);
          }
        }
        for (const ch of Array.from(stack.children)) {
          if (!wantedUids.has(ch.dataset.stepUid)) ch.remove();
        }
      }
    }

    const rolloverSlot = turnEl.querySelector('.turn-rollover-slot');
    const rolloverKey = (!isLoopOpen && compactSteps.length)
      ? compactSteps.map((cs) => `${getStepUid(cs)}:${cs.label || ''}`).join('|')
      : '';
    if (rolloverSlot.dataset.key !== rolloverKey) {
      rolloverSlot.dataset.key = rolloverKey;
      rolloverSlot.innerHTML = '';
      if (rolloverKey) {
        for (const cs of compactSteps) {
          const card = document.createElement('div');
          card.className = 'compact-card';
          syncCompactCardElement(card, `${msgKey}:ro:${getStepUid(cs)}`, cs.label, cs.compactInfo);
          rolloverSlot.appendChild(card);
        }
      }
    }

    const proseSlot = turnEl.querySelector('.turn-prose-slot');
    if (proseSlot.dataset.text !== proseText) {
      proseSlot.dataset.text = proseText;
      proseSlot.innerHTML = proseText ? `<div class="turn-prose">${renderMarkdown(proseText)}</div>` : '';
    }

    const liveBar = turnEl.querySelector('.turn-live-bar');
    const showLiveBar = isActiveStreaming && !proseText;
    liveBar.classList.toggle('hidden', !showLiveBar);
    if (showLiveBar) {
      if (!liveBar.dataset.hasWave) {
        liveBar.innerHTML = `${strataWaveHtml('sm')}<span class="turn-live-text"></span>`;
        liveBar.dataset.hasWave = '1';
      }
      const liveTextEl = liveBar.querySelector('.turn-live-text');
      const liveTxt = m._focus || 'Thinking...';
      if (liveTextEl && liveTextEl.textContent !== liveTxt) liveTextEl.textContent = liveTxt;
    }

    const contSlot = turnEl.querySelector('.turn-continue-slot');
    const showCont = !isActiveStreaming && Boolean(m.pausedAtLimit);
    const contLabel = `▶ Paused at ${m.pausedAtRounds || 50} steps — Continue`;
    if (contSlot.dataset.on !== String(showCont) || contSlot.dataset.lbl !== contLabel) {
      contSlot.dataset.on = String(showCont);
      contSlot.dataset.lbl = contLabel;
      contSlot.innerHTML = showCont
        ? `<div><button class="btn btn-primary btn-sm msg-continue" data-midx="${msgIdx}">${escapeHtml(contLabel)}</button></div>`
        : '';
    } else if (showCont) {
      const btn = contSlot.querySelector('.msg-continue');
      if (btn) btn.dataset.midx = String(msgIdx);
    }

    const footerSlot = turnEl.querySelector('.turn-footer-slot');
    const stats = m.tokensPerSec ? `${m.outputTokens || 0} tok · ${m.tokensPerSec.toFixed(1)} tok/s` : '';
    const footerKey = isActiveStreaming ? 'hidden' : `${msgIdx}|${stats}`;
    if (footerSlot.dataset.key !== footerKey) {
      footerSlot.dataset.key = footerKey;
      footerSlot.innerHTML = isActiveStreaming
        ? ''
        : `<div class="turn-footer">` +
            (stats ? `<span class="tabular">${escapeHtml(stats)}</span>` : '') +
            `<button class="link-btn msg-copy" data-midx="${msgIdx}">Copy</button>` +
            `<button class="link-btn msg-regen" data-midx="${msgIdx}">Regenerate</button>` +
          `</div>`;
    }
  }

  function createUserMessageElement(m) {
    const imgHtml = m.imageDataUrl ? `<img class="msg-img" src="${escapeHtml(m.imageDataUrl)}" alt="Attached" />` : '';
    const tagsHtml = m.attachmentNames?.length
      ? `<div class="msg-att-tags">${m.attachmentNames.map((n) => `<span class="msg-att-tag">📄 ${escapeHtml(n)}</span>`).join('')}</div>`
      : '';
    const row = document.createElement('div');
    row.className = 'msg-user';
    row.innerHTML = `<div class="user-bubble">${imgHtml}${tagsHtml}${escapeHtml(m.content).replace(/\n/g, '<br>')}</div>`;
    return row;
  }

  function appendUserMessageDom(chat, m) {
    const list = $('messages-list');
    if (!chat || !list || list.dataset.chatId !== chat.id) {
      renderMessages();
      return;
    }
    $('empty-state')?.classList.add('hidden');
    list.appendChild(createUserMessageElement(m));
    if (state.autoFollow) scrollViewportToBottom(false);
    else updateScrollBottomButton();
  }

  function appendAssistantTurnDom(chat, m, idx, isActive) {
    const list = $('messages-list');
    if (!chat || !list || list.dataset.chatId !== chat.id) {
      renderMessages();
      return;
    }
    $('empty-state')?.classList.add('hidden');
    const turnEl = createAssistantTurnElement();
    syncAssistantTurnDom(turnEl, m, idx, isActive);
    if (isActive) state.activeTurnEl = turnEl;
    list.appendChild(turnEl);
    if (state.autoFollow) scrollViewportToBottom(false);
    else updateScrollBottomButton();
  }

  function renderMessages() {
    const chat = activeChat();
    const empty = $('empty-state');
    const list = $('messages-list');
    state.activeTurnEl = null;

    if (!chat || !chat.messages.length) {
      list.dataset.chatId = chat?.id || '';
      empty.classList.remove('hidden');
      list.innerHTML = '';
      updateScrollBottomButton();
      renderContextMeter();
      return;
    }

    list.dataset.chatId = chat.id;
    empty.classList.add('hidden');
    list.innerHTML = '';
    const frag = document.createDocumentFragment();

    chat.messages.forEach((m, idx) => {
      if (m.isCompactNotice) {
        const div = document.createElement('div');
        div.className = 'compact-card divider';
        syncCompactCardElement(div, m.id || `cm-${idx}`, m.content, m.compactInfo);
        frag.appendChild(div);
        return;
      }
      if (m.role === 'user') {
        frag.appendChild(createUserMessageElement(m));
        return;
      }

      const isActive = state.isStreaming && m === state.activeAssistantMsg;
      const turnEl = createAssistantTurnElement();
      syncAssistantTurnDom(turnEl, m, idx, isActive);
      if (isActive) state.activeTurnEl = turnEl;
      frag.appendChild(turnEl);
    });

    list.appendChild(frag);

    if (state.autoFollow) {
      scrollViewportToBottom(false);
    } else {
      updateScrollBottomButton();
    }
    renderContextMeter();
  }

  let lastCtxMeterAt = 0;
  function scheduleActiveTurnRender(assistantMsg) {
    if (!state.activeTurnEl) {
      renderMessages();
      return;
    }
    if (state.rafPending) return;
    state.rafPending = true;
    requestAnimationFrame(() => {
      state.rafPending = false;
      const chat = activeChat();
      if (!chat || !state.activeTurnEl) return;
      const idx = chat.messages.indexOf(assistantMsg);
      if (idx < 0) return;
      syncAssistantTurnDom(state.activeTurnEl, assistantMsg, idx, state.isStreaming);
      if (state.autoFollow) {
        scrollViewportToBottom(false);
      } else {
        updateScrollBottomButton();
      }
      const now = performance.now();
      if (!state.isStreaming || now - lastCtxMeterAt >= 250) {
        lastCtxMeterAt = now;
        renderContextMeter();
      }
    });
  }

  function renderAttachments() {
    const bar = $('attachments-bar');
    if (!state.attachments.length) {
      bar.classList.add('hidden');
      bar.innerHTML = '';
      return;
    }
    bar.classList.remove('hidden');
    bar.innerHTML = state.attachments
      .map((a, i) => `<div class="att-chip"><span>${a.isImage ? '🖼️' : '📄'} ${escapeHtml(a.name)}</span><button class="icon-btn-sm" data-rm-att="${i}">✕</button></div>`)
      .join('');
  }

  function serializeChatForDisk(chat) {
    if (!chat) return chat;
    const compactIdx = Math.max(0, chat.compactedCount || 0);
    const messages = (chat.messages || []).map((m, idx) => {
      const cleanMsg = {};
      for (const [k, v] of Object.entries(m)) {
        if (!k.startsWith('_')) cleanMsg[k] = v;
      }
      if (Array.isArray(m.steps)) {
        const isCompactedHistory = idx < compactIdx;
        cleanMsg.steps = m.steps.map((s) => {
          const cs = {};
          for (const [k, v] of Object.entries(s)) {
            if (!k.startsWith('_')) cs[k] = v;
          }
          if (isCompactedHistory) {
            if (typeof cs.result === 'string' && cs.result.length > 1500) {
              cs.result = `${cs.result.slice(0, 1500)}\n... [archived]`;
            }
            if (cs.type === 'thought' && typeof cs.text === 'string' && cs.text.length > 1200) {
              cs.text = `${cs.text.slice(0, 1200)}\n... [archived]`;
            }
          }
          return cs;
        });
      }
      return cleanMsg;
    });
    const out = {};
    for (const [k, v] of Object.entries(chat)) {
      if (!k.startsWith('_')) out[k] = v;
    }
    out.messages = messages;
    return out;
  }

  let persistChatTimer = null;
  const dirtyChats = new Map();
  function persistChats(targetChat = null, immediate = false) {
    const chat = targetChat || activeChat();
    clearTimeout(persistChatTimer);
    if (!chat) {
      dirtyChats.clear();
      rpc('saveChats', state.chats.map(serializeChatForDisk)).catch(() => {});
      return Promise.resolve();
    }
    dirtyChats.set(chat.id, chat);
    const flush = () => {
      const batch = [...dirtyChats.values()];
      dirtyChats.clear();
      for (const c of batch) {
        rpc('saveChat', serializeChatForDisk(c)).catch(() => {});
      }
    };
    if (immediate) {
      flush();
      return Promise.resolve();
    }
    persistChatTimer = setTimeout(flush, 300);
    return Promise.resolve();
  }

  async function persistProjects() {
    const res = await rpc('saveProjects', state.projects);
    if (Array.isArray(res?.mcpServers)) {
      state.mcpServers = res.mcpServers;
      renderMcpControls();
    }
    if (Array.isArray(res?.chats)) {
      state.chats = res.chats;
      if (!state.chats.some((c) => c.id === state.activeChatId) && state.chats.length > 0) {
        state.activeChatId = state.chats[0].id;
      }
      renderChats();
    }
  }

  function createNewChat(mode = 'auto') {
    const normalizedMode = typeof mode === 'string' ? mode : 'auto';
    const id = `chat-${Date.now()}`;
    const p = activePreset();
    const targetProjectId = normalizedMode === 'scratch' ? null : (state.filterProjectId || null);
    if (normalizedMode === 'scratch' && state.filterProjectId) {
      state.filterProjectId = null;
      renderProjects();
      refreshStrataRules();
    }
    const proj = targetProjectId ? state.projects.find((x) => x.id === targetProjectId) : null;
    const chat = {
      id,
      title: 'New Chat',
      projectId: targetProjectId,
      presetId: p?.id || null,
      updatedAt: Date.now(),
      compactedSummary: null,
      compactedCount: 0,
      lastTotalTokens: 0,
      messages: []
    };
    state.chats.unshift(chat);
    state.activeChatId = id;
    state.autoFollow = true;
    closeFilePreview();
    hydrateTouchedFilesFromChat(chat);
    refreshSidebarWorkspaceFiles();
    renderProjects();
    renderChats();
    renderMessages();
    persistChats(chat, true);
    showToast(proj
      ? `New project chat — saved in ${proj.name}/.strata/chats`
      : 'New separate chat — saved in ~/StrataWorkspace/.strata/chats');
    $('prompt-input').focus();
  }

  function renderComposerBadges() {
    const vb = $('composer-verify-badge');
    const verifyOn = Boolean(state.studioSettings?.verifyBuilds);
    if (vb) {
      vb.textContent = verifyOn ? '✓ Verify: ON' : 'Verify: Off';
      vb.classList.toggle('verify-on', verifyOn);
    }
    const rb = $('composer-rules-badge');
    if (rb) {
      const hasRules = Boolean(state.strataRules?.exists);
      rb.textContent = hasRules ? 'STRATA.md ✓' : '+ STRATA.md';
      rb.classList.toggle('rules-on', hasRules);
      rb.title = hasRules
        ? `Loaded rules from ${state.strataRules.path} (click to open)`
        : 'Optional project-specific rules (general coding skills are already built in — click to create STRATA.md)';
    }
  }

  async function refreshStrataRules() {
    try {
      const proj = activeProjectForChat();
      const folderPath = proj?.folderPath || state.defaultWorkspaceDir || '';
      state.strataRules = await rpc('getStrataRules', { folderPath });
    } catch {
      state.strataRules = { exists: false, path: '', content: '' };
    }
    renderComposerBadges();
    if (!$('mcp-drawer')?.classList.contains('hidden')) {
      renderSkillsList();
    }
  }

  function getAvailableWorkflows() {
    const proj = activeProjectForChat();
    const projWfs = Array.isArray(proj?.workflows) ? proj.workflows.map((w) => ({ ...w, scope: 'project' })) : [];
    const globalWfs = Array.isArray(state.studioSettings?.workflows) ? state.studioSettings.workflows.map((w) => ({ ...w, scope: 'global' })) : [];
    const seen = new Set();
    const merged = [];
    for (const w of [...projWfs, ...globalWfs]) {
      const key = String(w.slash || '').trim().toLowerCase();
      if (!key || seen.has(key)) continue;
      seen.add(key);
      merged.push(w);
    }
    return merged;
  }

  function renderSlashMenu() {
    const menu = $('slash-menu');
    const ta = $('prompt-input');
    if (!menu || !ta) return;

    const val = ta.value;
    if (!val.startsWith('/')) {
      if (!menu.classList.contains('hidden')) menu.classList.add('hidden');
      state.slashMatches = [];
      return;
    }
    const match = val.match(/^\/([a-zA-Z0-9_-]*)$/);
    if (!match) {
      menu.classList.add('hidden');
      state.slashMatches = [];
      return;
    }

    const q = match[1].toLowerCase();
    const wfs = getAvailableWorkflows().filter((w) =>
      !q || w.slash.toLowerCase().includes(q) || (w.title || '').toLowerCase().includes(q)
    );
    state.slashMatches = wfs;
    if (!wfs.length) {
      menu.classList.add('hidden');
      return;
    }

    if (state.slashActiveIdx >= wfs.length) state.slashActiveIdx = 0;
    menu.innerHTML = wfs.map((w, idx) =>
      `<button type="button" class="slash-item ${idx === state.slashActiveIdx ? 'active' : ''}" data-slash-pick="${escapeHtml(w.slash)}">` +
        `<span class="slash-item-left">` +
          `<span class="slash-cmd">/${escapeHtml(w.slash)}</span>` +
          `<span class="slash-title">${escapeHtml(w.title || w.prompt)}</span>` +
        `</span>` +
        `<span class="slash-scope">${escapeHtml(w.scope)}</span>` +
      `</button>`
    ).join('');
    menu.classList.remove('hidden');
  }

  function expandSlashCommand(rawText) {
    const m = String(rawText || '').trim().match(/^\/([a-zA-Z0-9_-]+)(?:\s+([\s\S]*))?$/);
    if (!m) return rawText;
    const cmd = m[1].toLowerCase();
    const rest = (m[2] || '').trim();
    const wf = getAvailableWorkflows().find((w) => w.slash.toLowerCase() === cmd);
    if (!wf) return rawText;
    return rest ? `${wf.prompt}\n\nTarget / Details:\n${rest}` : wf.prompt;
  }

  function renderWorkflowsModalList() {
    const list = $('workflows-list');
    if (!list) return;
    const proj = activeProjectForChat();
    const projWfs = (proj?.workflows || []).map((w) => ({ ...w, scope: 'project' }));
    const globalWfs = (state.studioSettings?.workflows || []).map((w) => ({ ...w, scope: 'global' }));
    const all = [...projWfs, ...globalWfs];
    const scopeSel = $('wf-scope');
    if (scopeSel) {
      scopeSel.querySelector('option[value="project"]').disabled = !proj;
      if (!proj && scopeSel.value === 'project') scopeSel.value = 'global';
    }
    if (!all.length) {
      list.innerHTML = `<div class="list-item-sub">No workflows saved yet.</div>`;
      return;
    }
    list.innerHTML = all.map((w) =>
      `<div class="workflow-row">` +
        `<div class="workflow-head">` +
          `<div class="slash-item-left"><span class="slash-cmd">/${escapeHtml(w.slash)}</span><span>${escapeHtml(w.title || '')}</span><span class="slash-scope">${escapeHtml(w.scope)}</span></div>` +
          `<button type="button" class="btn btn-ghost btn-xs" data-del-wf="${escapeHtml(w.id)}" data-wf-scope="${escapeHtml(w.scope)}">Delete</button>` +
        `</div>` +
        `<div class="workflow-prompt">${escapeHtml(w.prompt)}</div>` +
      `</div>`
    ).join('');
  }

  function renderSkillsList() {
    const list = $('mcp-skills-list');
    if (!list) return;
    const skills = Array.isArray(state.skills) ? state.skills : [];
    const disabledSet = new Set((state.studioSettings?.disabledSkills || []).map((x) => String(x).toLowerCase()));
    if (!skills.length) {
      list.innerHTML = `<div class="list-item-sub">No skills loaded.</div>`;
      return;
    }
    list.innerHTML = skills.map((sk) => {
      const enabled = !disabledSet.has(String(sk.id).toLowerCase());
      const trigLabel = sk.always
        ? 'Active · Always'
        : ((sk.triggers || []).slice(0, 4).join(', ') + ((sk.triggers || []).length > 4 ? '…' : ''));
      return (
        `<div class="mcp-server-card">` +
          `<div class="mcp-server-head">` +
            `<div class="status-pill"><span class="dot ${enabled ? 'dot-running' : 'dot-stopped'}"></span>` +
            `<span>${escapeHtml(sk.name)}</span>` +
            `<span class="list-item-sub">(${escapeHtml(enabled ? (sk.always ? trigLabel : `Auto: ${trigLabel || 'keyword'}`) : 'Disabled')})</span></div>` +
            `<input type="checkbox" class="toggle-chk skill-toggle" data-skill="${escapeHtml(sk.id)}" ${enabled ? 'checked' : ''} />` +
          `</div>` +
          (sk.description ? `<div class="list-item-sub" style="margin-top:4px">${escapeHtml(sk.description)}</div>` : '') +
        `</div>`
      );
    }).join('');
  }

  function selectActiveSkills(chat) {
    const skills = Array.isArray(state.skills) ? state.skills : [];
    if (!skills.length) return [];
    const disabledSet = new Set((state.studioSettings?.disabledSkills || []).map((x) => String(x).toLowerCase()));
    const latestUsers = (chat?.messages || []).filter((m) => m.role === 'user').slice(-2)
      .map((m) => m._fullText || m.content || '');
    const haystack = `${chat?.title || ''} ${latestUsers.join(' ')}`.toLowerCase();

    const alwaysList = [];
    const matchedList = [];
    for (const sk of skills) {
      if (!sk.content?.trim() || disabledSet.has(String(sk.id).toLowerCase())) continue;
      if (sk.always) {
        alwaysList.push(sk);
      } else if (Array.isArray(sk.triggers) && sk.triggers.some((t) => t && haystack.includes(String(t).toLowerCase()))) {
        matchedList.push(sk);
      }
    }
    return [...alwaysList.slice(0, 1), ...matchedList.slice(0, 2)];
  }

  function buildApiMessages(chat, preset, project) {
    const apiMessages = [];
    const sysParts = [];
    if (project?.instructions?.trim()) sysParts.push(project.instructions.trim());
    if (state.strataRules?.exists && state.strataRules.content?.trim()) {
      sysParts.push(`## Project Rules (STRATA.md)\n${state.strataRules.content.trim()}`);
    }
    const activeSkills = selectActiveSkills(chat);
    if (activeSkills.length) {
      const skillBlock = activeSkills.map((sk) => `### ${sk.name}\n${sk.content.trim()}`).join('\n\n');
      sysParts.push(`## Active Coding Skills\n${skillBlock}`);
    }
    if (preset?.systemPrompt?.trim()) sysParts.push(preset.systemPrompt.trim());

    const enabledTools = getEnabledTools();
    if (enabledTools.length > 0) {
      const wsRoot = project?.folderPath || state.defaultWorkspaceDir;
      let toolSys =
        `You have autonomous tools available (filesystem, code, shell, web, fetch, browser). ` +
        `The active workspace folder is "${wsRoot}". Always pass full absolute paths inside "${wsRoot}" to filesystem__* tools (never bare relative paths). ` +
        `Use code__search first to find symbols or strings across files in one call instead of reading files one by one. ` +
        `Use shell__run_command (PowerShell with VS BuildTools — cl, cmake, msbuild, ninja — on PATH) to build, compile, test, or run scripts. ` +
        `For long-running dev servers (python -m http.server, npm run dev, node server.js), ALWAYS pass background=true (and ready_port) to shell__run_command instead of Start-Process, .bat, or .vbs hacks — Strata Studio keeps the server alive across turns, auto-replaces old servers on that port, and lets you stop it with shell__stop_background. ` +
        `Use browser__check_page to verify web apps or local static HTML/JS/CSS files directly (pass either a URL OR a local index.html path — it auto-serves local folders with HTTP cache disabled, checks pointer clicks, CSS hidden/overlay bugs, eval_js state, and canvas animation). NEVER launch msedge.exe, chrome.exe, or raw Node CDP scripts via shell__run_command. ` +
        `Use web__search first to find real verified URLs and snippets before calling fetch__fetch (never guess URLs or fetch search engines directly). ` +
        `Work step-by-step until the user's request is completely finished. Use tools directly without asking.\n` +
        `Rules: Think briefly before calling tools. Never repeat a web__search query, fetch__fetch URL, or unchanged read-only tool call you already ran. ` +
        `For large files (>250 lines), NEVER dump the entire file in one filesystem__write_file call (it can hit max_tokens and truncate). Split large apps into modular files, make targeted filesystem__edit_file edits, or write ~250 lines with filesystem__write_file followed by filesystem__append_file. ` +
        `If a tool/command fails 2–3 times for the same missing compiler/dependency, stop retrying scripts and clearly report what is needed.`;
      if (state.studioSettings?.verifyBuilds) {
        toolSys += `\nBUILD VERIFICATION GATE (ENABLED): Before declaring any code edit or build task finished, you MUST run the workspace's build or test command via shell__run_command and confirm Exit code: 0.`;
      }
      sysParts.push(toolSys);
    }
    if (chat.compactedSummary) {
      sysParts.push(
        `## Working Rollover Summary (Earlier Progress)\n${chat.compactedSummary}\n\n` +
        `Continue cleanly toward the user's LATEST request. Reason briefly about what you already have from the summary above and proceed directly to the next concrete action or final answer; do not repeat completed tool calls, already-fetched URLs, or re-read unchanged files.`
      );
    }
    if (sysParts.length) {
      apiMessages.push({ role: 'system', content: sysParts.join('\n\n') });
    }

    const startIdx = Math.max(0, chat.compactedCount || 0);
    const slice = chat.messages.slice(startIdx).filter((m) => !m.isCompactNotice);

    for (let i = 0; i < slice.length; i++) {
      const m = slice[i];

      if (m.role === 'user') {
        const text = m._fullText || m.content;
        if (m.imageDataUrl) {
          apiMessages.push({
            role: 'user',
            content: [
              { type: 'text', text },
              { type: 'image_url', image_url: { url: m.imageDataUrl } }
            ]
          });
        } else {
          apiMessages.push({ role: 'user', content: text });
        }
      } else if (m.role === 'assistant') {
        if (Array.isArray(m.steps)) {
          const isCurrentTurn = (i === slice.length - 1);
          const activeSteps = m.steps.filter((s) => !s.compacted);
          if (isCurrentTurn) {
            // Reconstruct OpenAI rounds cleanly for the active turn (preserving reasoning_content)
            let pendingText = '';
            let pendingThought = '';
            let roundTools = [];
            let activeRoundKey = null;

            const flushToolRound = () => {
              if (!roundTools.length) return;
              const asstMsg = {
                role: 'assistant',
                content: pendingText,
                tool_calls: roundTools.map((tc) => ({
                  id: tc.id,
                  type: 'function',
                  function: { name: tc.name, arguments: tc.arguments || '{}' }
                }))
              };
              if (pendingThought) {
                asstMsg.reasoning_content = pendingThought.slice(-2400);
              }
              apiMessages.push(asstMsg);
              for (const tc of roundTools) {
                apiMessages.push({ role: 'tool', tool_call_id: tc.id, content: tc.result || '' });
              }
              pendingText = '';
              pendingThought = '';
              roundTools = [];
              activeRoundKey = null;
            };

            for (let si = 0; si < activeSteps.length; si++) {
              const st = activeSteps[si];
              if (st.type === 'text') {
                flushToolRound();
                pendingText += (pendingText ? '\n' : '') + (st.text || '');
              } else if (st.type === 'compact' || st.type === 'checkpoint') {
                flushToolRound();
              } else if (st.type === 'thought') {
                if (roundTools.length > 0) flushToolRound();
                if (st.text) {
                  pendingThought += (pendingThought ? '\n' : '') + st.text;
                }
              } else if (st.type === 'tool' && (st.status === 'done' || st.status === 'denied')) {
                const rk = st.round ?? 'legacy';
                if (roundTools.length > 0 && st.round != null && activeRoundKey !== rk) {
                  flushToolRound();
                }
                activeRoundKey = rk;
                roundTools.push(st);
              }
            }
            flushToolRound();
            const finalText = [pendingText, m.content].filter(Boolean).join('\n');
            if (finalText) {
              apiMessages.push({ role: 'assistant', content: finalText });
            }
          } else {
            // Completed earlier turn: keep only final reply (never glue pre-tool narrations together)
            let collapsed = (m.content || '').trim();
            if (!collapsed) {
              const lastTextStep = [...activeSteps].reverse().find((s) => s.type === 'text' && s.text?.trim());
              if (lastTextStep) collapsed = lastTextStep.text.trim();
            }
            if (!collapsed) {
              const tools = activeSteps.filter((s) => s.type === 'tool');
              if (tools.length) {
                collapsed = `[Earlier turn ran ${tools.length} tool call(s); last: ${tools.slice(-3).map((t) => t.name).join(', ')}]`;
              }
            }
            if (collapsed) {
              apiMessages.push({ role: 'assistant', content: collapsed });
            }
          }
        } else if (m.toolCalls?.length) {
          apiMessages.push({
            role: 'assistant',
            content: m.content || '',
            tool_calls: m.toolCalls.map((tc) => ({
              id: tc.id,
              type: 'function',
              function: { name: tc.name, arguments: tc.arguments || '{}' }
            }))
          });
          for (const tc of m.toolCalls) {
            apiMessages.push({ role: 'tool', tool_call_id: tc.id, content: tc.result || '' });
          }
        } else if (m.content) {
          apiMessages.push({ role: 'assistant', content: m.content });
        }
      }
    }

    return apiMessages;
  }

  async function compactChatHistory(chat, preset, project, activeAssistantMsg = null, silent = false) {
    if (state.compaction.active) return false;

    const startIdx = chat.compactedCount || 0;
    const activeMsgs = chat.messages.slice(startIdx).filter((m) => !m.isCompactNotice);
    const firstUserMsg = chat.messages.find((m) => m.role === 'user');
    const latestUserMsg = [...chat.messages].reverse().find((m) => m.role === 'user');
    const originalGoal = (firstUserMsg?._fullText || firstUserMsg?.content || '').slice(0, 1000);
    const latestGoal = (latestUserMsg && latestUserMsg !== firstUserMsg)
      ? (latestUserMsg._fullText || latestUserMsg.content || '').slice(0, 1000)
      : '';
    const preTokens = estimateChatTokens(chat);

    const fetchedUrlSet = new Set();
    const writtenFileSet = new Set();
    let lastShellInfo = null;
    let lastBuildShellInfo = null;
    for (const m of chat.messages) {
      if (Array.isArray(m.steps)) {
        for (const st of m.steps) {
          if (st.type === 'tool') {
            let a = {};
            try { a = JSON.parse(st.arguments || '{}'); } catch { }
            if (st.name === 'fetch__fetch' && a.url) {
              fetchedUrlSet.add(String(a.url).trim());
            } else if (st.status === 'done' && !st.isError && /^filesystem__(write_file|edit_file|append_file|move_file)$/i.test(st.name || '')) {
              const fp = String(a.destination || a.path || '').trim();
              if (fp) writtenFileSet.add(fp);
            } else if (st.status === 'done' && st.name === 'shell__run_command' && a.command) {
              const cmdClean = String(a.command).replace(/\s+/g, ' ').trim();
              const resLines = String(st.result || '').split(/\r?\n/).map((l) => l.trimEnd()).filter(Boolean);
              const tailSummary = resLines.length <= 4
                ? resLines.join(' | ')
                : [resLines[0], '...', ...resLines.slice(-3)].join(' | ');
              const info = {
                cmd: cmdClean.slice(0, 600),
                summary: tailSummary.slice(0, 450)
              };
              lastShellInfo = info;
              const isReadProbe = /^\s*(?:powershell\s+-\w+\s+["']?)?(?:Get-Content|Select-String|Get-ChildItem|Measure-Object|dir|ls|cat|type)\b/i.test(cmdClean);
              const isBuildOrRun = /\b(?:godot|dotnet|msbuild|cmake|ninja|npm|npx|node|python|pytest|cargo|rustc|cl\.exe)\b|\.exe\b|\.bat\b/i.test(cmdClean);
              if (!isReadProbe && isBuildOrRun) {
                lastBuildShellInfo = info;
              }
            }
          }
        }
      }
    }
    const fetchedUrls = [...fetchedUrlSet].slice(-25);
    const activeProjRoot = String(project?.folderPath || '').trim().toLowerCase();
    const allWritten = [...writtenFileSet];
    const projWritten = activeProjRoot
      ? allWritten.filter((fp) => fp.toLowerCase().startsWith(activeProjRoot))
      : [];
    const writtenFiles = (projWritten.length ? projWritten : allWritten).slice(-25);

    const summarizeToolForHandoff = (st) => {
      const name = st.name || 'tool';
      let a = {};
      try { a = JSON.parse(st.arguments || '{}'); } catch { }
      if (/^filesystem__(write_file|append_file)$/i.test(name) && a.path) {
        const body = String(a.content || '');
        const lineCount = body ? body.split(/\r?\n/).length : 0;
        const decls = [];
        for (const ln of body.split(/\r?\n/)) {
          const t = ln.trim();
          if (/^(?:func |class |const |enum |export |var [a-z_]+\s*:|function |async function |public |private |def |class\s+[A-Z]|##\s+)/.test(t)) {
            decls.push(t.slice(0, 72));
            if (decls.length >= 18) break;
          }
        }
        const declPart = decls.length ? ` | key declarations: ${decls.join('; ')}` : '';
        return `TOOL ${name}(path="${a.path}", ${lineCount} lines${declPart}) -> ${String(st.result || '').slice(0, 260)}`;
      }
      if (/^filesystem__edit_file$/i.test(name) && a.path) {
        const edits = Array.isArray(a.edits) ? a.edits : [];
        const editSummary = edits.slice(0, 5).map((e) => String(e.newText || '').replace(/\s+/g, ' ').trim().slice(0, 110)).filter(Boolean).join(' ; ');
        return `TOOL ${name}(path="${a.path}", ${edits.length || 1} patch(es): ${editSummary}) -> ${String(st.result || '').slice(0, 260)}`;
      }
      return `TOOL ${name}(${(st.arguments || '').slice(0, 280)}) -> ${(st.result || '').slice(0, 420)}`;
    };

    const headerLines = [];
    if (originalGoal) headerLines.push(`ORIGINAL USER GOAL:\n${originalGoal}`);
    if (latestGoal) headerLines.push(`CURRENT USER REQUEST (LATEST):\n${latestGoal}`);
    if (writtenFiles.length) headerLines.push(`FILES CREATED/MODIFIED ON DISK (EXACT FULL PATHS):\n${writtenFiles.join('\n')}`);
    if (lastBuildShellInfo) headerLines.push(`LAST BUILD / RUN / TEST COMMAND & RESULT (PRESERVE EXACT PATHS):\n${lastBuildShellInfo.cmd}\n=> ${lastBuildShellInfo.summary}`);
    if (lastShellInfo && lastShellInfo !== lastBuildShellInfo) headerLines.push(`LAST SHELL COMMAND & RESULT:\n${lastShellInfo.cmd}\n=> ${lastShellInfo.summary}`);
    if (fetchedUrls.length) headerLines.push(`ALREADY FETCHED URLS (DO NOT RE-FETCH):\n${fetchedUrls.join('\n')}`);
    if (chat.compactedSummary) headerLines.push(`PREVIOUS SUMMARY:\n${chat.compactedSummary}`);
    const bodyLines = [];

    const estimateMsgChars = (m) => {
      let c = (m._fullText || m.content || '').length;
      if (Array.isArray(m.steps)) {
        for (const st of m.steps) {
          if (!st.compacted) {
            c += (st.text?.length || 0) + (st.arguments?.length || 0) + (st.result?.length || 0);
          }
        }
      }
      return c;
    };

    const appendMsgLines = (m) => {
      if (m.role === 'user') {
        bodyLines.push(`USER: ${(m._fullText || m.content).slice(0, 1500)}`);
      } else if (m.role === 'assistant') {
        if (Array.isArray(m.steps)) {
          for (const st of m.steps) {
            if (st.compacted) continue;
            if (st.type === 'tool') {
              bodyLines.push(summarizeToolForHandoff(st));
            } else if (st.type === 'text' && st.text) {
              bodyLines.push(`ASSISTANT: ${st.text.slice(0, 1000)}`);
            }
          }
        }
        if (m.content) bodyLines.push(`ASSISTANT: ${m.content.slice(0, 1500)}`);
      }
    };

    let mode = 'none';
    let newCompactedIdx = chat.compactedCount || 0;
    let compactMsgCount = 0;
    let stepCutoffList = [];
    let stepTargetMsg = activeAssistantMsg;
    let keepRecent = 0;

    if (activeAssistantMsg) {
      // Mid-turn: compact all messages before [currentUser, activeAssistantMsg] AND earlier steps of activeAssistantMsg
      if (activeMsgs.length > 2) {
        keepRecent = 2;
        compactMsgCount = activeMsgs.length - keepRecent;
        for (const m of activeMsgs.slice(0, compactMsgCount)) appendMsgLines(m);
      }

      if (Array.isArray(activeAssistantMsg.steps)) {
        const uncompacted = activeAssistantMsg.steps.filter((s) => !s.compacted && s.type !== 'compact' && s.type !== 'checkpoint');
        const roundKeys = [];
        const charsByRound = new Map();
        for (let idx = 0; idx < uncompacted.length; idx++) {
          const st = uncompacted[idx];
          const rk = st.round != null ? `r:${st.round}` : `i:${idx}`;
          if (!roundKeys.length || roundKeys[roundKeys.length - 1] !== rk) roundKeys.push(rk);
          const sc = (st.text?.length || 0) + (st.arguments?.length || 0) + (st.result?.length || 0);
          charsByRound.set(rk, (charsByRound.get(rk) || 0) + sc);
        }

        const lastRk = roundKeys[roundKeys.length - 1];
        const keepLast = roundKeys.length > 0 && (charsByRound.get(lastRk) || 0) <= 16000;
        const keepRoundSet = new Set(keepLast ? [lastRk] : []);

        if (roundKeys.length > (keepLast ? 1 : 0)) {
          const keptRoundNotes = [];
          const oversizedLastRoundNotes = [];
          let keptHasEdit = false;
          for (let idx = 0; idx < uncompacted.length; idx++) {
            const st = uncompacted[idx];
            const rk = st.round != null ? `r:${st.round}` : `i:${idx}`;
            if (keepRoundSet.has(rk)) {
              if (st.type === 'tool') {
                let a = {};
                try { a = JSON.parse(st.arguments || '{}'); } catch { }
                const isEdit = /^filesystem__(write_file|edit_file|append_file|move_file)$/i.test(st.name || '');
                if (isEdit) keptHasEdit = true;
                const detail = a.destination || a.path || a.command || st.arguments || '';
                keptRoundNotes.push(`- ${st.name}(${String(detail).replace(/\s+/g, ' ').trim().slice(0, 180)})`);
              } else if (st.type === 'text' && st.text?.trim()) {
                keptRoundNotes.push(`- ASSISTANT: ${st.text.trim().slice(0, 180)}`);
              }
              continue;
            }
            stepCutoffList.push(st);
            if (st.type === 'tool') {
              const summaryLine = summarizeToolForHandoff(st);
              bodyLines.push(summaryLine);
              if (!keepLast && rk === lastRk) {
                oversizedLastRoundNotes.push(summaryLine);
              }
            } else if (st.type === 'text' && st.text) {
              bodyLines.push(`ASSISTANT: ${st.text.slice(0, 1000)}`);
            }
          }
          if (keptRoundNotes.length > 0 && stepCutoffList.length > 0) {
            const editWarn = keptHasEdit
              ? ' — edits occurred AFTER earlier checks, so do NOT claim build/tests already passed after this'
              : '';
            bodyLines.push(
              `IN-FLIGHT KEPT ROUND (still visible below after rollover${editWarn}):\n${keptRoundNotes.join('\n')}`
            );
          } else if (oversizedLastRoundNotes.length > 0) {
            bodyLines.push(
              `IN-FLIGHT LATEST ROUND JUST COMPLETED (large write compacted — capture exact features/paths below and proceed straight to building/testing instead of re-reading):\n${oversizedLastRoundNotes.join('\n')}`
            );
          }
        }
      }

      if (compactMsgCount > 0 && stepCutoffList.length > 0) mode = 'both';
      else if (compactMsgCount > 0) mode = 'messages';
      else if (stepCutoffList.length > 0) mode = 'steps';
    } else if (activeMsgs.length > 0) {
      // Between turns: compact aggressively so context drops sharply
      const lastMsg = activeMsgs[activeMsgs.length - 1];
      if (lastMsg.role === 'user' && activeMsgs.length >= 2) {
        mode = 'messages';
        keepRecent = 1;
        compactMsgCount = activeMsgs.length - 1;
        for (const m of activeMsgs.slice(0, compactMsgCount)) appendMsgLines(m);
      } else {
        const totalActiveChars = activeMsgs.reduce((sum, m) => sum + estimateMsgChars(m), 0);
        if (activeMsgs.length >= 2 || totalActiveChars >= 800) {
          mode = 'messages';
          keepRecent = 0;
          compactMsgCount = activeMsgs.length;
          for (const m of activeMsgs) appendMsgLines(m);
        }
      }
    }

    if (mode === 'messages' || mode === 'both') {
      if (keepRecent === 0) {
        newCompactedIdx = chat.messages.length;
      } else {
        let seen = 0;
        for (let i = chat.messages.length - 1; i >= 0; i--) {
          if (!chat.messages[i].isCompactNotice) {
            seen++;
            if (seen === keepRecent) { newCompactedIdx = i; break; }
          }
        }
      }
    }

    if (mode === 'none') {
      if (!silent) showToast('Conversation is already concise enough.');
      return false;
    }

    const itemsCount = mode === 'both'
      ? compactMsgCount + stepCutoffList.length
      : (mode === 'messages' ? compactMsgCount : stepCutoffList.length);
    clearTimeout(state.compaction.hideTimer);
    const startedAt = performance.now();
    let prefillTicker = null;

    setCompactionProgress({
      active: true,
      done: false,
      startedAt,
      pct: 8,
      stage: 'Preparing transcript',
      detail: `${itemsCount} ${mode === 'messages' ? 'messages' : 'steps'} · ${fmtK(preTokens)} tok`,
      preview: ''
    }, activeAssistantMsg);

    try {
      const MAX_COMPACT_TRANSCRIPT_CHARS = 28000;
      const headerText = headerLines.join('\n\n');
      const budgetForBody = Math.max(4000, MAX_COMPACT_TRANSCRIPT_CHARS - headerText.length - 80);
      const keptBody = [];
      let bodyChars = 0;
      for (let i = bodyLines.length - 1; i >= 0; i--) {
        const line = bodyLines[i];
        const clipped = line.length > budgetForBody ? line.slice(0, budgetForBody) : line;
        const addLen = clipped.length + (keptBody.length ? 2 : 0);
        if (bodyChars + addLen > budgetForBody && keptBody.length > 0) break;
        keptBody.push(clipped);
        bodyChars += addLen;
      }
      keptBody.reverse();
      if (keptBody.length < bodyLines.length) {
        keptBody.unshift('[... earlier steps truncated to fit compaction budget ...]');
      }
      const transcriptText = [headerText, keptBody.join('\n\n')].filter(Boolean).join('\n\n');

      setCompactionProgress({
        pct: 18,
        stage: 'Analyzing context',
        detail: `${fmtK(transcriptText.length)} chars`
      }, activeAssistantMsg);

      let simPct = 18;
      prefillTicker = setInterval(() => {
        simPct = Math.min(30, simPct + 2);
        setCompactionProgress({ pct: simPct, stage: 'Analyzing context' }, activeAssistantMsg);
      }, 350);

      const summaryResp = await fetch(`${state.apiBaseUrl}/v1/chat/completions`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        signal: state.abortController?.signal,
        body: JSON.stringify({
          model: state.engineStatus.activeModelName || 'local',
          messages: [
            {
              role: 'system',
              content: 'Create a tight continuation handoff so an autonomous agent can seamlessly resume mid-task after context rollover without re-reading unchanged files or losing commands. Include: 1) Original Goal & Latest User Request, 2) Completed Work & Exact Full File Paths (plus what features/declarations were added to written files), 3) Key Findings & Decisions, 4) Exact Immediate Next Step to Continue with exact build/test binary paths & commands from LAST BUILD / RUN / TEST COMMAND (never invent placeholders), 5) Already-Inspected Files, Directories & Fetched URLs (do NOT re-read already-written files unless a specific edit patch failed). If an IN-FLIGHT KEPT ROUND or IN-FLIGHT LATEST ROUND JUST COMPLETED edited files after the last build/test, explicitly state that those new edits still need verification. Max 380 words.'
            },
            { role: 'user', content: transcriptText }
          ],
          stream: true,
          temperature: 0.2,
          max_tokens: 900,
          reasoning_effort: 'off',
          chat_template_kwargs: { enable_thinking: false }
        })
      });

      if (!summaryResp.ok) throw new Error(`Compaction failed (HTTP ${summaryResp.status})`);

      const reader = summaryResp.body.getReader();
      const decoder = new TextDecoder();
      let sseBuf = '';
      let summaryText = '';
      let summaryTokens = 0;

      while (true) {
        const { done, value } = await reader.read();
        if (done) break;
        sseBuf += decoder.decode(value, { stream: true });
        const lines = sseBuf.split('\n');
        sseBuf = lines.pop() || '';
        for (const line of lines) {
          const trimmed = line.trim();
          if (!trimmed.startsWith('data:')) continue;
          const payload = trimmed.slice(5).trim();
          if (payload === '[DONE]') continue;
          try {
            const parsed = JSON.parse(payload);
            const deltaText = parsed.choices?.[0]?.delta?.content || '';
            if (deltaText) {
              if (prefillTicker) { clearInterval(prefillTicker); prefillTicker = null; }
              summaryText += deltaText;
              summaryTokens++;
              const genPct = Math.min(88, Math.round(30 + 58 * (1 - Math.exp(-summaryTokens / 260))));
              setCompactionProgress({
                pct: genPct,
                stage: 'Summarizing handoff',
                detail: `${summaryTokens} tok`,
                preview: collapseWs(summaryText.slice(-140))
              }, activeAssistantMsg);
            }
          } catch { }
        }
      }
      if (prefillTicker) { clearInterval(prefillTicker); prefillTicker = null; }

      summaryText = summaryText.trim();
      if (!summaryText) return false;

      setCompactionProgress({
        pct: 92,
        stage: 'Recalculating context tokens',
        detail: `${summaryTokens} tok`,
        preview: ''
      }, activeAssistantMsg);

      chat.compactedSummary = summaryText;

      let insertedCompactTarget = null;
      if (mode === 'messages' || mode === 'both') {
        insertedCompactTarget = {
          id: `compact-${Date.now()}`,
          role: 'system',
          isCompactNotice: true,
          content: `Compacted context (${fmtK(preTokens)} tok → summary + recent turns)`,
          timestamp: Date.now()
        };
        chat.messages.splice(newCompactedIdx, 0, insertedCompactTarget);
        chat.compactedCount = newCompactedIdx + 1;
      }
      if ((mode === 'steps' || mode === 'both') && stepTargetMsg && stepCutoffList.length) {
        for (const st of stepCutoffList) st.compacted = true;
        const lastCompacted = stepCutoffList[stepCutoffList.length - 1];
        const insertAt = lastCompacted ? stepTargetMsg.steps.indexOf(lastCompacted) + 1 : stepTargetMsg.steps.length;
        const stepCard = {
          type: 'compact',
          label: `Context rolled over (${fmtK(preTokens)} tok → summary + last round)`
        };
        stepTargetMsg.steps.splice(insertAt, 0, stepCard);
        if (!insertedCompactTarget) insertedCompactTarget = stepCard;
      }

      chat.lastTotalTokens = 0;
      chat._charsAtLastUsage = 0;

      try {
        const apiMsgs = buildApiMessages(chat, preset, project);
        const tokResp = await fetch(`${state.apiBaseUrl}/tokenize`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ content: JSON.stringify(apiMsgs) })
        });
        if (tokResp.ok) {
          const tokData = await tokResp.json();
          if (Array.isArray(tokData.tokens)) {
            chat.lastTotalTokens = tokData.tokens.length;
            chat._charsAtLastUsage = computeActiveChars(chat);
          }
        }
      } catch { }

      const postTokens = estimateChatTokens(chat);
      const savedTokens = Math.max(0, preTokens - postTokens);
      const savedPct = preTokens > 0 ? Math.max(0, Math.round((savedTokens / preTokens) * 100)) : 0;
      const durationSec = Number(((performance.now() - startedAt) / 1000).toFixed(1));
      const summaryWords = summaryText.split(/\s+/).filter(Boolean).length;
      const compactInfo = {
        mode,
        preTokens,
        postTokens,
        savedTokens,
        savedPct,
        itemsCount,
        transcriptChars: transcriptText.length,
        summaryWords,
        durationSec,
        summary: summaryText
      };

      if (insertedCompactTarget) {
        insertedCompactTarget.compactInfo = compactInfo;
        if (insertedCompactTarget.isCompactNotice) {
          insertedCompactTarget.content = `Compacted ${itemsCount} item${itemsCount === 1 ? '' : 's'} · ${fmtK(preTokens)} → ${fmtK(postTokens)} tok (−${savedPct}%)`;
        } else {
          insertedCompactTarget.label = `Rolled over ${itemsCount} steps · ${fmtK(preTokens)} → ${fmtK(postTokens)} tok (−${savedPct}%)`;
        }
      }

      setCompactionProgress({
        active: false,
        done: true,
        pct: 100,
        stage: 'Compaction complete',
        detail: `${fmtK(preTokens)} → ${fmtK(postTokens)} tok (−${savedPct}%)`,
        preview: ''
      });

      state.compaction.hideTimer = setTimeout(() => {
        state.compaction.done = false;
        renderCompactionBanner();
      }, 3500);

      if (mode === 'messages' || mode === 'both') {
        renderMessages();
      } else if (activeAssistantMsg) {
        scheduleActiveTurnRender(activeAssistantMsg);
      } else {
        renderMessages();
      }
      renderContextMeter();
      await persistChats();
      if (!silent) showToast(`Compacted ${fmtK(preTokens)} → ${fmtK(postTokens)} tok (−${savedPct}%)`);
      return true;
    } finally {
      if (prefillTicker) clearInterval(prefillTicker);
      if (!state.compaction.done) {
        state.compaction.active = false;
        renderCompactionBanner();
      }
    }
  }

  async function maybeAutoCompact(chat, preset, project, activeAssistantMsg = null) {
    if (!state.studioSettings?.autoCompact) return false;
    const ctx = preset?.ctx || 65536;
    const pct = state.studioSettings?.autoCompactThresholdPct || 72;
    const currentTokens = estimateChatTokens(chat);
    if (currentTokens >= Math.floor(ctx * (pct / 100))) {
      return await compactChatHistory(chat, preset, project, activeAssistantMsg, false);
    }
    return false;
  }

  function waitForToolApproval(tcId) {
    return new Promise((resolve) => {
      state.approvalResolvers.set(tcId, resolve);
    });
  }

  async function sendMessage(overridePrompt = null) {
    if (state.isStreaming) return;
    if (state.engineStatus.state !== 'running') {
      showToast('Wait for the local model engine to finish loading (or open Explore to download a model).');
      return;
    }

    const input = $('prompt-input');
    const rawInput = (overridePrompt !== null ? overridePrompt : input.value).trim();
    if (!rawInput && !state.attachments.length) return;
    $('slash-menu')?.classList.add('hidden');
    const rawText = expandSlashCommand(rawInput);

    if (!activeChat()) createNewChat();
    const chat = activeChat();
    const preset = activePreset();
    const project = activeProjectForChat();

    const textAtts = state.attachments.filter((a) => !a.isImage);
    const imgAtt = state.attachments.find((a) => a.isImage) || null;

    let userVisibleText = rawText;
    let promptForModel = rawText;
    if (textAtts.length) {
      const filesBlock = textAtts
        .map((a) => `\n\n--- File: ${a.name} ---\n\`\`\`\n${a.content}\n\`\`\``)
        .join('');
      promptForModel = (rawText || 'Please review the attached file(s).') + filesBlock;
    }

    const userMsg = {
      id: `m-${Date.now()}`,
      role: 'user',
      content: userVisibleText || '(attached file)',
      imageDataUrl: imgAtt ? imgAtt.content : null,
      attachmentNames: textAtts.map((a) => a.name),
      _fullText: promptForModel,
      timestamp: Date.now()
    };

    const assistantMsg = {
      id: `m-${Date.now() + 1}`,
      role: 'assistant',
      content: '',
      steps: [],
      tokensPerSec: null,
      outputTokens: 0,
      pausedAtLimit: false,
      _focus: 'Thinking...',
      timestamp: Date.now()
    };

    if (!chat.messages.length) {
      chat.title = (userVisibleText || textAtts[0]?.name || 'Image Chat').slice(0, 44);
    }
    chat.messages.push(userMsg, assistantMsg);
    chat.updatedAt = Date.now();
    state.autoFollow = true;
    state.isStreaming = true;
    state.abortController = new AbortController();
    state.activeAssistantMsg = assistantMsg;

    if (overridePrompt === null) {
      input.value = '';
      input.style.height = 'auto';
    }
    state.attachments = [];
    $('btn-send').classList.add('hidden');
    $('btn-stop-gen').classList.remove('hidden');

    renderAttachments();
    renderChats();
    appendUserMessageDom(chat, userMsg);
    appendAssistantTurnDom(chat, assistantMsg, chat.messages.length - 1, true);

    try {
      await refreshStrataRules();
      await maybeAutoCompact(chat, preset, project, assistantMsg);
    } catch (err) {
      if (err?.name === 'AbortError' || state.abortController?.signal.aborted) {
        state.isStreaming = false;
        state.abortController = null;
        state.activeAssistantMsg = null;
        $('btn-send').classList.remove('hidden');
        $('btn-stop-gen').classList.add('hidden');
        return;
      }
      showToast(`Pre-send step skipped: ${err?.message || 'error'}`);
    }
    await runAgentLoop(chat, preset, project, assistantMsg);
  }

  function finalizeStaleRunningSteps(chat) {
    if (!Array.isArray(chat?.messages)) return false;
    let changed = false;
    for (const m of chat.messages) {
      if (!Array.isArray(m?.steps)) continue;
      for (const s of m.steps) {
        if (!s) continue;
        if (s._streaming) {
          delete s._streaming;
          changed = true;
        }
        if (s.type === 'tool' && s.status === 'running') {
          s.status = 'done';
          s.isError = true;
          if (!s.result) s.result = 'Interrupted before completion.';
          changed = true;
        }
      }
    }
    return changed;
  }

  function normalizeToolSig(name, parsedArgs) {
    if (name === 'fetch__fetch') {
      const normUrl = String(parsedArgs?.url || '').trim().replace(/\/+$/, '').toLowerCase();
      const startIdx = Number(parsedArgs?.start_index || 0);
      return `fetch:${normUrl}:${startIdx}`;
    }
    if (name === 'web__search') {
      const normQ = String(parsedArgs?.query || '').trim().replace(/\s+/g, ' ').toLowerCase();
      const scope = String(parsedArgs?.scope || 'general').toLowerCase();
      return `search:${normQ}:${scope}`;
    }
    const obj = parsedArgs && typeof parsedArgs === 'object' ? parsedArgs : {};
    return `${name}:${JSON.stringify(obj, Object.keys(obj).sort())}`;
  }

  async function runOnTrackSupervisor(chat, assistantMsg) {
    try {
      const latestUser = [...(chat.messages || [])].reverse().find((m) => m.role === 'user');
      const goal = String(latestUser?._fullText || latestUser?.content || '').replace(/\s+/g, ' ').trim().slice(0, 450);
      const recentTools = (assistantMsg?.steps || [])
        .filter((st) => st.type === 'tool' && st.status === 'done')
        .slice(-10);
      if (!recentTools.length) return null;

      const traceLines = recentTools.map((st) => {
        const argStr = String(st.arguments || '').replace(/\s+/g, ' ').trim().slice(0, 120);
        const rawRes = String(st.result || '').trim();
        const resLines = rawRes.split('\n').map((l) => l.trim()).filter(Boolean);
        let preview;
        if (st.name === 'shell__run_command' && !st.isError && resLines.length <= 1 && /^Exit code:\s*0\b/i.test(resLines[0] || '')) {
          preview = '(Exit code 0, empty output)';
        } else {
          preview = rawRes.replace(/\s+/g, ' ').slice(0, 140) || '(empty)';
        }
        return `r=${st.round ?? '?'} ${st.name}(${argStr}) => ${preview}`;
      });

      const resp = await fetch(`${state.apiBaseUrl}/v1/chat/completions`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        signal: state.abortController?.signal,
        body: JSON.stringify({
          model: state.engineStatus.activeModelName || 'local',
          messages: [
            {
              role: 'system',
              content:
                'You supervise an autonomous coding agent. Review the user\'s goal and the agent\'s recent tool calls. ' +
                'Reply ONLY with compact JSON: {"on_track": true|false, "reason": "concise 1-sentence diagnosis", "next_step": "concrete next action if off track, else empty string"}. ' +
                'Set on_track=false ONLY if the agent is clearly spinning (e.g., grepping/probing symbols one-by-one, repeating empty searches, or looping without making progress). ' +
                'Set on_track=true if it is making real progress.'
            },
            {
              role: 'user',
              content: `USER GOAL:\n${goal || '(unknown)'}\n\nRECENT TOOL CALLS (oldest to newest):\n${traceLines.join('\n')}`
            }
          ],
          stream: false,
          temperature: 0.1,
          max_tokens: 220,
          reasoning_effort: 'off',
          chat_template_kwargs: { enable_thinking: false }
        })
      });
      if (!resp.ok) return null;
      const data = await resp.json();
      let raw = data.choices?.[0]?.message?.content || '';
      raw = raw.replace(/```json\s*/gi, '').replace(/```/g, '').trim();
      const m = raw.match(/\{[\s\S]*\}/);
      if (!m) return null;
      const obj = JSON.parse(m[0]);
      if (typeof obj.on_track !== 'boolean') return null;
      return {
        on_track: obj.on_track,
        reason: String(obj.reason || '').trim(),
        next_step: String(obj.next_step || '').trim()
      };
    } catch (err) {
      if (err?.name === 'AbortError') throw err;
      return null;
    }
  }

  async function runAgentLoop(chat, preset, project, existingAssistantMsg = null) {
    state.isStreaming = true;
    if (!state.abortController || state.abortController.signal.aborted) {
      state.abortController = new AbortController();
    }
    $('btn-send').classList.add('hidden');
    $('btn-stop-gen').classList.remove('hidden');

    const assistantMsg = existingAssistantMsg || {
      id: `m-${Date.now()}`,
      role: 'assistant',
      content: '',
      steps: [],
      tokensPerSec: null,
      outputTokens: 0,
      pausedAtLimit: false,
      timestamp: Date.now()
    };

    if (!existingAssistantMsg) {
      chat.messages.push(assistantMsg);
    } else {
      assistantMsg.pausedAtLimit = false;
    }

    const maxRounds = Math.max(0, Number(state.studioSettings?.maxAgentRounds ?? 50));
    let overflowRetried = false;
    let nextRoundSeq = assistantMsg.steps.reduce((mx, s) => Math.max(mx, (s.round ?? -1) + 1), 0);

    state.activeAssistantMsg = assistantMsg;
    assistantMsg._focus = assistantMsg._focus || 'Thinking...';
    state.agentRun = {
      active: true,
      chatTitle: chat.title || 'Chat',
      round: 1,
      maxRounds,
      startedAt: Date.now(),
      focus: assistantMsg._focus,
      trackStatus: ''
    };
    if (state.activeTurnEl && chat.messages.includes(assistantMsg)) {
      syncAssistantTurnDom(state.activeTurnEl, assistantMsg, chat.messages.indexOf(assistantMsg), true);
    } else {
      renderMessages();
    }
    renderActivitySidebar();
    syncActivityTicker();
    const seenFsReads = new Set();
    const seenFetchCalls = new Set();
    for (const cm of chat.messages) {
      if (Array.isArray(cm.steps)) {
        for (const st of cm.steps) {
          if (st.type === 'tool' && st.status === 'done' && (st.name === 'fetch__fetch' || st.name === 'web__search')) {
            try {
              const pa = JSON.parse(st.arguments || '{}');
              if (pa.url || pa.query) seenFetchCalls.add(normalizeToolSig(st.name, pa));
            } catch { }
          }
        }
      }
    }
    let fetchCallsThisTurn = 0;
    let searchCallsThisTurn = 0;
    let lastShellSig = '';
    let consecutiveShellFailures = 0;
    let lastFailedShellSig = '';
    let identicalFailCount = 0;
    let consecutiveBlockedRounds = 0;
    let forceFinalizeNoTools = false;
    let pendingLengthRecovery = false;
    let pendingToolTruncationRecovery = '';
    let pendingEmptyRecovery = '';
    let lengthRecoveryCount = 0;
    let emptyRoundRetries = 0;
    let roundsSinceEdit = 0;
    let consecutiveEmptyShells = 0;
    let pendingOnTrackNudge = '';
    let lastGentleCheckRound = -10;
    let lastSupervisorRound = -10;
    let consecutiveOffTrack = 0;

    try {
      for (let round = 0; maxRounds === 0 || round < maxRounds; round++) {
        if (state.abortController.signal.aborted) break;

        if (round > 0) {
          await maybeAutoCompact(chat, preset, project, assistantMsg);
        }

        const currentRoundSeq = nextRoundSeq++;

        // Preserve any prior round narration inside steps before streaming next round
        if (assistantMsg.content && round > 0) {
          assistantMsg.steps.push({ type: 'text', round: currentRoundSeq - 1, text: assistantMsg.content });
          assistantMsg.content = '';
        }

        const apiMessages = buildApiMessages(chat, preset, project);
        const enabledTools = getEnabledTools();
        const effort = preset?.reasoningEffort || 'low';
        const roundEffort = (pendingLengthRecovery || pendingToolTruncationRecovery || pendingEmptyRecovery) ? 'low' : effort;
        if (pendingLengthRecovery) {
          const lastThought = [...(assistantMsg.steps || [])].reverse().find((s) => s.type === 'thought' && s.text);
          const tailHint = lastThought ? `\n\nLast part of your interrupted analysis:\n${lastThought.text.slice(-1400)}` : '';
          apiMessages.push({
            role: 'user',
            content: `[System: Your previous round hit max_tokens (${preset?.maxTokens ?? 8192}) while reasoning before emitting a tool call or reply.${tailHint}\n\nProceed directly now with your next concrete tool call or concise answer — keep reasoning brief.]`
          });
          pendingLengthRecovery = false;
        }
        if (pendingToolTruncationRecovery) {
          apiMessages.push({
            role: 'user',
            content: `[System: Your previous tool call (${pendingToolTruncationRecovery}) was truncated at max_tokens (${preset?.maxTokens ?? 8192}) before finishing, so it was NOT executed and no file was written. Do NOT rewrite the entire file in one huge call. Keep reasoning brief and either split into smaller modular files (<=250 lines each), use targeted filesystem__edit_file patches, or write the first ~250 lines with filesystem__write_file and append the rest with filesystem__append_file.]`
          });
          pendingToolTruncationRecovery = '';
        }
        if (pendingEmptyRecovery) {
          apiMessages.push({ role: 'user', content: pendingEmptyRecovery });
          pendingEmptyRecovery = '';
        }
        if (pendingOnTrackNudge) {
          apiMessages.push({ role: 'user', content: pendingOnTrackNudge });
          pendingOnTrackNudge = '';
        }

        const temp = preset?.temperature ?? 0.7;
        const presPen = preset?.presencePenalty ?? 1.3;
        const dryMult = preset?.dryMultiplier ?? 0.5;
        const thinkBudget = resolveThinkingBudget(preset, roundEffort);

        const minP = Math.max(0, Math.min(1, Number(preset?.minP ?? 0.05) || 0));
        const body = {
          model: state.engineStatus.activeModelName || 'local',
          messages: apiMessages,
          stream: true,
          stream_options: { include_usage: true },
          temperature: temp,
          top_p: preset?.topP ?? 0.9,
          top_k: preset?.topK ?? 20,
          max_tokens: preset?.maxTokens ?? 8192,
          repeat_penalty: preset?.repeatPenalty ?? 1.05,
          reasoning_effort: roundEffort,
          chat_template_kwargs: { enable_thinking: roundEffort !== 'off' }
        };
        if (minP > 0) body.min_p = minP;
        if (temp > 0) {
          if (presPen > 0) body.presence_penalty = presPen;
          if (dryMult > 0) body.dry_multiplier = dryMult;
        }
        if (roundEffort !== 'off' && thinkBudget > 0) {
          body.thinking_budget = thinkBudget;
        }

        if (enabledTools.length > 0 && !forceFinalizeNoTools) {
          body.tools = enabledTools.map((t) => ({
            type: 'function',
            function: {
              name: t.qualifiedName,
              description: (t.description || '').slice(0, 260),
              parameters: t.inputSchema
            }
          }));
        }

        const estPromptTok = estimateChatTokens(chat);
        const reqStartedAt = performance.now();
        let headersReceived = false;
        let roundPhase = 'prefill'; // 'prefill' | 'thinking' | 'writing' | 'tools'
        let thinkStartedAt = 0;
        let thoughtStep = null;
        let thoughtStart = 0;
        let roundThoughtTokens = 0;
        const useTimeMode = state.studioSettings?.progressDisplayMode === 'time';

        const formatPrefillFocus = (now) => {
          const elapsedSec = Math.max(0, (now - reqStartedAt) / 1000);
          if (useTimeMode) {
            return headersReceived ? `Thinking... (${elapsedSec.toFixed(1)}s)` : `Prefilling ${fmtK(estPromptTok)} tok (${elapsedSec.toFixed(1)}s)`;
          }
          return headersReceived ? `Thinking…` : `Prefilling ${fmtK(estPromptTok)} tok…`;
        };

        const formatThinkingFocus = (now) => {
          const thinkSec = Math.max(0, (now - (thinkStartedAt || reqStartedAt)) / 1000);
          if (useTimeMode) {
            return `Thinking... (${thinkSec.toFixed(1)}s)`;
          }
          return roundThoughtTokens > 0
            ? `Thinking · ${fmtK(roundThoughtTokens)} tok`
            : `Thinking…`;
        };

        assistantMsg._focus = formatPrefillFocus(performance.now());
        state.agentRun.round = round + 1;
        state.agentRun.focus = assistantMsg._focus;
        renderActivityAgentCard();
        scheduleActiveTurnRender(assistantMsg);

        let prefillTicker = setInterval(() => {
          if (state.abortController?.signal.aborted) return;
          const now = performance.now();
          if (roundPhase === 'prefill') {
            assistantMsg._focus = formatPrefillFocus(now);
            state.agentRun.focus = assistantMsg._focus;
            renderActivityAgentCard();
            scheduleActiveTurnRender(assistantMsg);
          } else if (roundPhase === 'thinking') {
            const thinkSec = Math.max(0, (now - (thinkStartedAt || reqStartedAt)) / 1000);
            if (thoughtStep && thoughtStep._streaming) {
              thoughtStep.durationSec = thinkSec;
            }
            assistantMsg._focus = formatThinkingFocus(now);
            state.agentRun.focus = assistantMsg._focus;
            renderActivityAgentCard();
            scheduleActiveTurnRender(assistantMsg);
          }
        }, 400);

        let finishReason = null;
        const roundToolBuilders = new Map();
        const roundToolSteps = [];
        const tStart = performance.now();
        let roundTokens = 0;

        try {
          const resp = await fetch(`${state.apiBaseUrl}/v1/chat/completions`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body),
            signal: state.abortController.signal
          });

          if (!resp.ok) {
            clearInterval(prefillTicker);
            prefillTicker = null;
            const errText = await resp.text();
            if (resp.status === 400 && !overflowRetried && /context|kv|prompt|too long|exceed/i.test(errText)) {
              overflowRetried = true;
              const compacted = await compactChatHistory(chat, preset, project, assistantMsg, false);
              if (compacted) {
                round--;
                continue;
              }
            }
            throw new Error(`HTTP ${resp.status}: ${errText}`);
          }

          headersReceived = true;
          const reader = resp.body.getReader();
          const decoder = new TextDecoder();
          let buffer = '';

          while (true) {
            const { done, value } = await reader.read();
            if (done) break;
            buffer += decoder.decode(value, { stream: true });
            const lines = buffer.split('\n');
            buffer = lines.pop() || '';

            for (const line of lines) {
              const trimmed = line.trim();
              if (!trimmed.startsWith('data:')) continue;
              const payload = trimmed.slice(5).trim();
              if (payload === '[DONE]') continue;
              try {
                const parsed = JSON.parse(payload);
                if (parsed.usage?.total_tokens) {
                  chat.lastTotalTokens = parsed.usage.total_tokens;
                  chat._charsAtLastUsage = computeActiveChars(chat);
                }
                if (parsed.timings?.predicted_per_second) {
                  assistantMsg.tokensPerSec = parsed.timings.predicted_per_second;
                }
                if (parsed.timings?.predicted_n) {
                  assistantMsg.outputTokens = (assistantMsg.outputTokens || 0) + parsed.timings.predicted_n;
                }

                const choice = parsed.choices?.[0];
                if (!choice) continue;
                if (choice.finish_reason) finishReason = choice.finish_reason;

                const delta = choice.delta;
                if (!delta) continue;

                const reasoningDelta = delta.reasoning_content ?? delta.reasoning ?? '';
                if (reasoningDelta) {
                  if (!thoughtStep) {
                    if (!thinkStartedAt) thinkStartedAt = performance.now();
                    thoughtStart = thinkStartedAt;
                    thoughtStep = { type: 'thought', round: currentRoundSeq, text: '', durationSec: 0, _streaming: true };
                    assistantMsg.steps.push(thoughtStep);
                  }
                  roundPhase = 'thinking';
                  thoughtStep._streaming = true;
                  thoughtStep.text += reasoningDelta;
                  roundThoughtTokens++;
                  const dur = Math.max(0, (performance.now() - thinkStartedAt) / 1000);
                  thoughtStep.durationSec = dur;
                  assistantMsg._focus = formatThinkingFocus(performance.now());
                  state.agentRun.focus = assistantMsg._focus;
                  roundTokens++;
                }

                if (delta.content) {
                  if (thoughtStep) {
                    thoughtStep.durationSec = Math.max(thoughtStep.durationSec || 0, (performance.now() - (thinkStartedAt || thoughtStart || reqStartedAt)) / 1000);
                    delete thoughtStep._streaming;
                  }
                  roundPhase = 'writing';
                  assistantMsg.content += delta.content;
                  const hasLeakedToolXml = /<tool_call\b|<function=/i.test(assistantMsg.content);
                  assistantMsg._focus = hasLeakedToolXml ? 'Preparing tool call...' : 'Writing response...';
                  state.agentRun.focus = assistantMsg._focus;
                  renderActivityAgentCard();
                  roundTokens++;
                }

                if (Array.isArray(delta.tool_calls)) {
                  if (thoughtStep) {
                    thoughtStep.durationSec = Math.max(thoughtStep.durationSec || 0, (performance.now() - (thinkStartedAt || thoughtStart || reqStartedAt)) / 1000);
                    delete thoughtStep._streaming;
                  }
                  roundPhase = 'tools';
                  for (const tcDelta of delta.tool_calls) {
                    const idx = tcDelta.index ?? 0;
                    let tc = roundToolBuilders.get(idx);
                    if (!tc) {
                      tc = {
                        type: 'tool',
                        round: currentRoundSeq,
                        id: tcDelta.id || `call_${Date.now()}_${round}_${idx}`,
                        name: '',
                        arguments: '',
                        status: 'running'
                      };
                      roundToolBuilders.set(idx, tc);
                      roundToolSteps.push(tc);
                      assistantMsg.steps.push(tc);
                    }
                    if (tcDelta.id) tc.id = tcDelta.id;
                    if (tcDelta.function?.name) tc.name += tcDelta.function.name;
                    if (tcDelta.function?.arguments) tc.arguments += tcDelta.function.arguments;
                    if (tc.name) {
                      assistantMsg._focus = `Preparing ${tc.name.replace('__', ' · ')}...`;
                      state.agentRun.focus = assistantMsg._focus;
                    }
                  }
                  renderActivityAgentCard();
                }

                const elapsed = (performance.now() - tStart) / 1000;
                if (elapsed > 0.12 && roundTokens > 0) {
                  assistantMsg.tokensPerSec = roundTokens / elapsed;
                }
                scheduleActiveTurnRender(assistantMsg);
              } catch { }
            }
          }
        } finally {
          if (prefillTicker) { clearInterval(prefillTicker); prefillTicker = null; }
        }
        if (thoughtStep) delete thoughtStep._streaming;

        const leakedToolMatch = (assistantMsg.content || '').match(/<tool_call\b[\s\S]*?(?:<function=([a-z0-9_.-]+)>)?|<function=([a-z0-9_.-]+)>/i);
        const hitLengthMidTool = finishReason === 'length' && (roundToolSteps.length > 0 || Boolean(leakedToolMatch));
        if (hitLengthMidTool) {
          const toolNames = roundToolSteps.map((t) => t.name).filter(Boolean);
          const leakedName = leakedToolMatch?.[1] || leakedToolMatch?.[2];
          if (leakedName && !toolNames.includes(leakedName)) toolNames.push(leakedName);
          for (const tc of roundToolSteps) {
            tc.status = 'done';
            tc.isError = true;
            tc.durationMs = 0;
            tc.result = 'Truncated at max_tokens before tool call finished (not executed). Split into smaller files, edit_file patches, or write_file + append_file chunks.';
          }
          assistantMsg.content = stripLeakedToolCallMarkup(assistantMsg.content);
          if (lengthRecoveryCount < 3 && (maxRounds === 0 || round < maxRounds - 1)) {
            lengthRecoveryCount++;
            pendingToolTruncationRecovery = toolNames.join(', ') || 'filesystem__write_file';
            assistantMsg._focus = 'Tool call hit token limit — retrying in smaller chunks...';
            state.agentRun.focus = assistantMsg._focus;
            scheduleActiveTurnRender(assistantMsg);
            continue;
          }
          assistantMsg.content = (assistantMsg.content ? `${assistantMsg.content}\n\n` : '') +
            '> **Note:** Tool call hit `max_tokens` before completing and was not executed. Click **Continue** (or raise Max Tokens in Presets).';
          assistantMsg.pausedAtLimit = true;
          break;
        }
        assistantMsg.content = stripLeakedToolCallMarkup(assistantMsg.content);

        if (finishReason === 'length' && !roundToolSteps.length) {
          if (!assistantMsg.content.trim()) {
            if (lengthRecoveryCount < 2 && (maxRounds === 0 || round < maxRounds - 1)) {
              lengthRecoveryCount++;
              pendingLengthRecovery = true;
              assistantMsg._focus = 'Hit token limit while thinking — continuing directly...';
              scheduleActiveTurnRender(assistantMsg);
              continue;
            }
            assistantMsg.content += '\n\n> **Note:** Hit `max_tokens` while thinking. Click **Continue** below (or lower Reasoning Effort / raise Max Tokens in Presets).';
            assistantMsg.pausedAtLimit = true;
            break;
          }
          assistantMsg.content += '\n\n> *(Output reached `max_tokens` limit — click **Continue** to finish.)*';
          assistantMsg.pausedAtLimit = true;
          break;
        }

        const hasExecutableToolCalls = roundToolSteps.length > 0 && roundToolSteps.some((tc) => {
          if (!tc.name || !tc.name.trim()) return false;
          if (!tc.arguments || !tc.arguments.trim()) return true;
          try { JSON.parse(tc.arguments); return true; } catch { return false; }
        });

        if (roundToolSteps.length > 0 && !hasExecutableToolCalls) {
          const toolNames = roundToolSteps.map((t) => t.name).filter(Boolean);
          for (const tc of roundToolSteps) {
            tc.status = 'done';
            tc.isError = true;
            tc.durationMs = 0;
            tc.result = 'Incomplete or malformed tool call arguments (not executed). Retry with valid JSON or smaller chunks.';
          }
          if (!state.abortController.signal.aborted && lengthRecoveryCount < 3 && (maxRounds === 0 || round < maxRounds - 1)) {
            lengthRecoveryCount++;
            pendingToolTruncationRecovery = toolNames.join(', ') || 'tool';
            assistantMsg._focus = 'Incomplete tool call — retrying...';
            state.agentRun.focus = assistantMsg._focus;
            scheduleActiveTurnRender(assistantMsg);
            continue;
          }
          assistantMsg.content = (assistantMsg.content ? `${assistantMsg.content}\n\n` : '') +
            '> **Note:** Tool call ended with incomplete arguments and was not executed. Click **Continue** to retry.';
          assistantMsg.pausedAtLimit = true;
          break;
        }

        if (!hasExecutableToolCalls) {
          if (!state.abortController.signal.aborted && leakedToolMatch && emptyRoundRetries < 2 && (maxRounds === 0 || round < maxRounds - 1)) {
            emptyRoundRetries++;
            pendingEmptyRecovery = '[System: Your previous tool call was emitted as raw text instead of a structured tool call and was not executed. Re-issue the tool call cleanly now or provide your final answer.]';
            assistantMsg._focus = 'Tool call emitted as text — retrying...';
            state.agentRun.focus = assistantMsg._focus;
            scheduleActiveTurnRender(assistantMsg);
            continue;
          }
          if (!state.abortController.signal.aborted && !assistantMsg.content.trim()) {
            if (emptyRoundRetries < 2 && (maxRounds === 0 || round < maxRounds - 1)) {
              emptyRoundRetries++;
              pendingEmptyRecovery = '[System: Your previous response returned no text or tool call. Continue immediately from your last step with the next tool call or a concise final summary for the user.]';
              assistantMsg._focus = 'Empty model response — continuing...';
              state.agentRun.focus = assistantMsg._focus;
              scheduleActiveTurnRender(assistantMsg);
              continue;
            }
            assistantMsg.content += '\n\n> *(Model stopped without producing a response — click **Continue** to resume.)*';
            assistantMsg.pausedAtLimit = true;
          }
          break;
        }
        lengthRecoveryCount = 0;
        emptyRoundRetries = 0;

        // Execute tool calls for this round
        const MAX_TOOLS_PER_ROUND = 6;
        const MAX_SHELLS_PER_ROUND = 2;
        let executedToolsThisRound = 0;
        let executedShellsThisRound = 0;
        let touchedFiles = false;
        let roundBlockedCount = 0;
        let roundDidEdit = false;
        let roundHadNonEmptyOutput = false;
        let roundHadEmptyShell = false;
        for (const tc of roundToolSteps) {
          if (state.abortController.signal.aborted) break;

          const isShellCap = tc.name === 'shell__run_command';
          if (executedToolsThisRound >= MAX_TOOLS_PER_ROUND || (isShellCap && executedShellsThisRound >= MAX_SHELLS_PER_ROUND)) {
            tc.status = 'done';
            tc.isError = false;
            tc.durationMs = 0;
            tc.result = 'Skipped: too many tool calls emitted in a single turn (max 6 total / 2 shell per round). Inspect the outputs of the calls above before issuing further commands.';
            scheduleActiveTurnRender(assistantMsg);
            continue;
          }

          if (state.studioSettings?.autoApproveTools === false) {
            tc.status = 'pending_approval';
            assistantMsg._focus = `Awaiting approval: ${tc.name.replace('__', ' · ')}`;
            scheduleActiveTurnRender(assistantMsg);
            const approved = await waitForToolApproval(tc.id);
            if (!approved) {
              tc.status = 'denied';
              tc.isError = true;
              tc.result = 'User denied this tool call.';
              scheduleActiveTurnRender(assistantMsg);
              continue;
            }
          }

          tc.status = 'running';
          assistantMsg._focus = `Running ${tc.name.replace('__', ' · ')}...`;
          scheduleActiveTurnRender(assistantMsg);

          let parsedArgs = {};
          try {
            parsedArgs = tc.arguments ? JSON.parse(tc.arguments) : {};
          } catch {
            parsedArgs = {};
          }

          const isMutatingFs = /^filesystem__(write_file|edit_file|append_file|create_directory|move_file|copy_file)$/i.test(tc.name);
          const isShell = tc.name === 'shell__run_command';
          const isSearch = tc.name === 'web__search';
          const isFetch = tc.name === 'fetch__fetch';
          const sig = normalizeToolSig(tc.name, parsedArgs);

          if (isMutatingFs) {
            seenFsReads.clear();
            lastShellSig = '';
          } else if (isShell) {
            if (sig === lastShellSig) {
              tc.status = 'done';
              tc.isError = false;
              tc.durationMs = 0;
              tc.result = 'Skipped duplicate shell command: you just ran this exact command with no file edits since. Inspect the prior output, fix any issues, or move on.';
              roundBlockedCount++;
              scheduleActiveTurnRender(assistantMsg);
              continue;
            }
          } else if (isSearch) {
            if (seenFetchCalls.has(sig)) {
              tc.status = 'done';
              tc.isError = false;
              tc.durationMs = 0;
              tc.result = `Skipped duplicate search: you already searched "${parsedArgs?.query || ''}". Use fetch__fetch on one of the returned URLs or answer the user.`;
              roundBlockedCount++;
              scheduleActiveTurnRender(assistantMsg);
              continue;
            }
            if (searchCallsThisTurn >= 6) {
              tc.status = 'done';
              tc.isError = false;
              tc.durationMs = 0;
              tc.result = 'Web search budget (6 searches) reached for this turn. Use already-found results or synthesize your answer.';
              roundBlockedCount++;
              scheduleActiveTurnRender(assistantMsg);
              continue;
            }
          } else if (isFetch) {
            if (seenFetchCalls.has(sig)) {
              tc.status = 'done';
              tc.isError = false;
              tc.durationMs = 0;
              tc.result = `Skipped duplicate fetch: you already fetched ${parsedArgs?.url || 'this URL'} earlier in this conversation. Do NOT fetch it again — synthesize your findings or move to the next concrete step.`;
              roundBlockedCount++;
              scheduleActiveTurnRender(assistantMsg);
              continue;
            }
            if (fetchCallsThisTurn >= 8) {
              tc.status = 'done';
              tc.isError = false;
              tc.durationMs = 0;
              tc.result = 'Web fetch budget (8 pages) reached for this turn. Stop fetching and provide a clear, complete answer using the information already gathered.';
              roundBlockedCount++;
              scheduleActiveTurnRender(assistantMsg);
              continue;
            }
          } else if (seenFsReads.has(sig)) {
            tc.status = 'done';
            tc.isError = false;
            tc.durationMs = 0;
            tc.result = 'Skipped duplicate call: you already ran this exact read-only call with no file edits since. Proceed to the next step or answer the user.';
            roundBlockedCount++;
            scheduleActiveTurnRender(assistantMsg);
            continue;
          }

          executedToolsThisRound++;
          if (isShell) executedShellsThisRound++;
          const toolCwd = project?.folderPath || state.defaultWorkspaceDir || '';
          const nonShellTaskId = !isShell ? `tool-${tc.id}` : null;

          if (nonShellTaskId) {
            pushActivityTask({
              id: nonShellTaskId,
              kind: 'tool',
              tool: tc.name,
              title: `${tc.name.replace('__', ' · ')} ${formatToolArgPreview(tc.arguments)}`.trim(),
              cwd: tc.name.startsWith('filesystem__') ? toolCwd : '',
              status: 'running',
              output: `Args: ${tc.arguments || '{}'}`,
              startedAt: Date.now(),
              durationMs: 0,
              exitCode: null,
              canCancel: false
            });
            renderActivitySidebar();
          }
          const res = await rpc('callMcpTool', { name: tc.name, arguments: parsedArgs, cwd: toolCwd });
          let resultContent = res.content;
          if (isMutatingFs && !res.isError) {
            consecutiveShellFailures = 0;
            lastFailedShellSig = '';
            identicalFailCount = 0;
            roundDidEdit = true;
          } else if (isShell) {
            lastShellSig = sig;
            seenFsReads.clear();
            touchedFiles = true;
            const shellLines = String(resultContent || '').trim().split('\n').map((l) => l.trim()).filter(Boolean);
            if (!res.isError && shellLines.length <= 1 && /^Exit code:\s*0\b/i.test(shellLines[0] || '')) {
              roundHadEmptyShell = true;
            } else {
              roundHadNonEmptyOutput = true;
            }
            if (!res.isError) {
              consecutiveShellFailures = 0;
              lastFailedShellSig = '';
              identicalFailCount = 0;
              if (/\b(Set-Content|Out-File|Add-Content|WriteAllText)\b/i.test(parsedArgs?.command || '')) {
                roundDidEdit = true;
              }
            } else {
              consecutiveShellFailures++;
              if (sig === lastFailedShellSig) identicalFailCount++;
              else { lastFailedShellSig = sig; identicalFailCount = 1; }
              if (consecutiveShellFailures >= 4) {
                resultContent = `${resultContent}\n\n[Note: ${consecutiveShellFailures} consecutive shell commands failed with no file edit in between. Check the exact error above; if a tool/SDK dependency is missing, report it clearly to the user instead of retrying.]`;
              }
            }
          } else if (isSearch) {
            seenFetchCalls.add(sig);
            searchCallsThisTurn++;
          } else if (isFetch) {
            seenFetchCalls.add(sig);
            fetchCallsThisTurn++;
            if (fetchCallsThisTurn >= 6 && !res.isError) {
              resultContent = `${resultContent}\n\n[System note: ${fetchCallsThisTurn}/8 web fetches used in this turn. Wrap up web research soon and synthesize your answer for the user.]`;
            }
          } else if (!isMutatingFs && !res.isError) {
            seenFsReads.add(sig);
          }

          if (nonShellTaskId) {
            const previewOut = String(resultContent || '');
            pushActivityTask({
              id: nonShellTaskId,
              status: res.isError ? 'error' : 'done',
              durationMs: res.durationMs || 0,
              output: `Args: ${tc.arguments || '{}'}\n\n${previewOut.slice(0, 4000)}`
            });
          }

          if (isMutatingFs && !res.isError) {
            const fp = parsedArgs?.destination || parsedArgs?.path || '';
            if (fp) recordTouchedFile(fp, tc.name.replace('filesystem__', ''));
          }

          tc.status = 'done';
          tc.result = resultContent;
          tc.isError = Boolean(res.isError);
          tc.durationMs = res.durationMs || 0;
          if (tc.name.startsWith('filesystem__')) touchedFiles = true;
          if (nonShellTaskId) renderActivitySidebar();
          scheduleActiveTurnRender(assistantMsg);
        }

        if (roundToolSteps.length > 0 && roundBlockedCount === roundToolSteps.length) {
          consecutiveBlockedRounds++;
          if (consecutiveBlockedRounds >= 3) forceFinalizeNoTools = true;
        } else {
          consecutiveBlockedRounds = 0;
        }

        if (roundDidEdit) {
          roundsSinceEdit = 0;
          consecutiveEmptyShells = 0;
          consecutiveOffTrack = 0;
        } else if (roundToolSteps.length > 0) {
          roundsSinceEdit++;
          if (roundHadEmptyShell && !roundHadNonEmptyOutput) {
            consecutiveEmptyShells++;
          } else if (roundHadNonEmptyOutput) {
            consecutiveEmptyShells = 0;
          }
        }

        if ((roundsSinceEdit >= 18 || consecutiveEmptyShells >= 8) && (round - lastSupervisorRound >= 8) && !state.abortController.signal.aborted) {
          lastSupervisorRound = round;
          lastGentleCheckRound = round;
          assistantMsg._focus = 'Running on-track supervisor check...';
          state.agentRun.focus = assistantMsg._focus;
          renderActivityAgentCard();
          scheduleActiveTurnRender(assistantMsg);

          const verdict = await runOnTrackSupervisor(chat, assistantMsg);
          if (verdict) {
            if (verdict.on_track) {
              consecutiveOffTrack = 0;
              state.agentRun.trackStatus = 'On-track: OK';
              assistantMsg.steps.push({
                type: 'checkpoint',
                round: currentRoundSeq,
                status: 'ok',
                label: 'On-track check: OK',
                detail: verdict.reason || 'Progress looks healthy.'
              });
            } else {
              consecutiveOffTrack++;
              if (consecutiveOffTrack >= 2) {
                state.agentRun.trackStatus = 'Paused (off-track)';
                assistantMsg.steps.push({
                  type: 'checkpoint',
                  round: currentRoundSeq,
                  status: 'paused',
                  label: 'On-track check: Paused',
                  detail: verdict.reason
                });
                assistantMsg.content += `\n\n> **Paused (On-Track Check):** ${verdict.reason}${verdict.next_step ? `\n> **Suggested next step:** ${verdict.next_step}` : ''}\n> Reply to steer or click **Continue**.`;
                assistantMsg.pausedAtLimit = true;
                scheduleActiveTurnRender(assistantMsg);
                renderActivityAgentCard();
                await persistChats();
                break;
              } else {
                state.agentRun.trackStatus = 'Redirected';
                assistantMsg.steps.push({
                  type: 'checkpoint',
                  round: currentRoundSeq,
                  status: 'redirect',
                  label: 'On-track check: Redirected',
                  detail: `${verdict.reason}${verdict.next_step ? ' → ' + verdict.next_step : ''}`
                });
                pendingOnTrackNudge = `[On-Track Supervisor Check]: You appear off-track (${verdict.reason}). Stop repetitive probing and take this concrete next step now: ${verdict.next_step || 'Batch any remaining search into one call, edit the required files, run a build, or summarize any blocker for the user.'}`;
              }
            }
            scheduleActiveTurnRender(assistantMsg);
            renderActivityAgentCard();
          }
        } else if ((roundsSinceEdit >= 12 || consecutiveEmptyShells >= 6) && (round - lastGentleCheckRound >= 8)) {
          lastGentleCheckRound = round;
          const latestUser = [...chat.messages].reverse().find((m) => m.role === 'user');
          const goalSnippet = String(latestUser?._fullText || latestUser?.content || '').replace(/\s+/g, ' ').trim().slice(0, 220);
          state.agentRun.trackStatus = 'Checkpoint nudge';
          assistantMsg.steps.push({
            type: 'checkpoint',
            round: currentRoundSeq,
            status: 'nudge',
            label: `On-track checkpoint (${roundsSinceEdit} rounds without edit)`,
            detail: 'Nudged to batch searches and move to editing/building.'
          });
          pendingOnTrackNudge = `[On-Track Checkpoint — Round ${round + 1}]: ${roundsSinceEdit} consecutive rounds without editing a file${consecutiveEmptyShells >= 6 ? ` (${consecutiveEmptyShells} empty-output shell probes)` : ''}. Verify you are still progressing toward "${goalSnippet}". Avoid probing symbols/files one-by-one — batch remaining checks into one command or code__search, then edit files, build, or report back.`;
          scheduleActiveTurnRender(assistantMsg);
          renderActivityAgentCard();
        }

        if (touchedFiles) {
          if (project) refreshProjectFiles(project.folderPath);
          refreshSidebarWorkspaceFiles();
        }
        persistChats(chat, false);

        if (maxRounds > 0 && round === maxRounds - 1) {
          assistantMsg.pausedAtLimit = true;
          assistantMsg.pausedAtRounds = maxRounds;
        }
      }
    } catch (err) {
      if (Array.isArray(assistantMsg.steps)) {
        for (const s of assistantMsg.steps) {
          if (s.status === 'running') {
            s.status = 'done';
            s.isError = true;
            if (!s.result) s.result = err.name === 'AbortError' ? 'Aborted.' : err.message;
          }
        }
      }
      if (err.name !== 'AbortError') {
        assistantMsg.content += `\n\n> **Error:** ${err.message}`;
      }
    } finally {
      state.isStreaming = false;
      state.abortController = null;
      state.activeAssistantMsg = null;
      state.agentRun = { active: false, chatTitle: '', round: 0, maxRounds: 50, startedAt: 0, focus: '', trackStatus: '' };
      delete assistantMsg._focus;
      finalizeStaleRunningSteps(chat);
      $('btn-send').classList.remove('hidden');
      $('btn-stop-gen').classList.add('hidden');
      chat.updatedAt = Date.now();
      if (state.activeTurnEl && chat.messages.includes(assistantMsg)) {
        const idx = chat.messages.indexOf(assistantMsg);
        syncAssistantTurnDom(state.activeTurnEl, assistantMsg, idx, false);
        state.activeTurnEl = null;
        if (state.autoFollow) scrollViewportToBottom(false);
        renderContextMeter();
      } else {
        renderMessages();
      }
      renderActivitySidebar();
      syncActivityTicker();
      persistChats(chat, true);
    }
  }

  // Unified Presets Modal
  function populateModelSelect(selectedPath) {
    const sel = $('p-model');
    if (!state.models.length) {
      sel.innerHTML = `<option value="${escapeHtml(selectedPath || '')}">${escapeHtml(selectedPath || 'No models found')}</option>`;
      return;
    }
    sel.innerHTML = state.models
      .map((m) => {
        const gb = (m.sizeBytes / (1024 * 1024 * 1024)).toFixed(1);
        return `<option value="${escapeHtml(m.path)}">${escapeHtml(m.name)} (${gb} GiB${m.hasMmproj ? ' + Vision' : ''})</option>`;
      })
      .join('');
    if (selectedPath) sel.value = selectedPath;
  }

  function loadPresetIntoForm(p) {
    state.editingPresetId = p.id;
    $('p-name').value = p.name || '';
    $('p-desc').value = p.description || '';
    $('p-system').value = p.systemPrompt || '';
    $('p-temp').value = p.temperature ?? 0.7;
    $('p-topp').value = p.topP ?? 0.9;
    $('p-topk').value = p.topK ?? 20;
    if ($('p-minp')) $('p-minp').value = p.minP ?? 0.05;
    $('p-maxtok').value = p.maxTokens ?? 8192;
    $('p-rep').value = p.repeatPenalty ?? 1.05;
    if ($('p-pres')) $('p-pres').value = p.presencePenalty ?? 1.3;
    if ($('p-dry')) $('p-dry').value = p.dryMultiplier ?? 0.5;
    if ($('p-thinkbudget')) $('p-thinkbudget').value = p.thinkingBudget ?? 0;
    if ($('p-backend')) $('p-backend').value = p.engineBackend || 'auto';
    populateModelSelect(p.modelPath);
    const ctxVal = p.ctx || 65536;
    $('p-ctx').value = String(ctxVal);
    syncPresetCtxLabel(ctxVal);
    $('p-kv').value = p.kv || 'q8';
    $('p-effort').value = p.reasoningEffort || 'low';
    $('p-threads').value = p.threads ?? 14;
    $('p-mtp').value = p.mtp ?? 0;
    $('p-chunk').value = p.chunk ?? 4096;
    $('p-short').value = p.shortThreshold ?? 129;
    $('p-cacheram').value = p.cacheRam ?? 512;
    $('p-vrammargin').value = p.vramMargin ?? 512;
    renderModalPresetList();
    updateRestartHint();
  }

  function readFormPreset() {
    return {
      id: state.editingPresetId || `preset-${Date.now()}`,
      name: $('p-name').value.trim() || 'Untitled Preset',
      description: $('p-desc').value.trim(),
      systemPrompt: $('p-system').value,
      temperature: Number($('p-temp').value) || 0,
      topP: Number($('p-topp').value) || 0.9,
      topK: parseInt($('p-topk').value, 10) || 20,
      minP: $('p-minp')?.value === '' ? 0.05 : Math.max(0, Math.min(1, Number($('p-minp')?.value) || 0)),
      maxTokens: parseInt($('p-maxtok').value, 10) || 8192,
      repeatPenalty: Number($('p-rep').value) || 1.05,
      presencePenalty: $('p-pres')?.value === '' ? 1.3 : Math.max(0, Number($('p-pres')?.value) || 0),
      dryMultiplier: $('p-dry')?.value === '' ? 0.5 : Math.max(0, Number($('p-dry')?.value) || 0),
      thinkingBudget: Math.max(0, parseInt($('p-thinkbudget')?.value, 10) || 0),
      engineBackend: $('p-backend')?.value || 'auto',
      modelPath: $('p-model').value,
      ctx: parseInt($('p-ctx').value, 10) || 65536,
      kv: $('p-kv').value || 'q8',
      reasoningEffort: $('p-effort').value || 'low',
      threads: parseInt($('p-threads').value, 10) || 14,
      mtp: parseInt($('p-mtp').value, 10) || 0,
      chunk: parseInt($('p-chunk').value, 10) || 4096,
      shortThreshold: parseInt($('p-short').value, 10) || 129,
      cacheRam: parseInt($('p-cacheram').value, 10) || 512,
      vramMargin: parseInt($('p-vrammargin').value, 10) || 512
    };
  }

  function willRequireRestart(draft) {
    const cur = activePreset();
    if (!cur) return true;
    return cur.modelPath !== draft.modelPath ||
      (cur.engineBackend || 'auto') !== (draft.engineBackend || 'auto') ||
      cur.ctx !== draft.ctx ||
      cur.kv !== draft.kv ||
      cur.threads !== draft.threads ||
      cur.mtp !== draft.mtp ||
      cur.chunk !== draft.chunk ||
      cur.shortThreshold !== draft.shortThreshold ||
      cur.cacheRam !== draft.cacheRam ||
      cur.vramMargin !== draft.vramMargin ||
      cur.reasoningEffort !== draft.reasoningEffort;
  }

  function updateRestartHint() {
    const draft = readFormPreset();
    $('preset-apply-hint').textContent = willRequireRestart(draft)
      ? 'Engine settings changed — Save & Apply will restart rustingstrata.exe'
      : 'Sampler/prompt only — Instant apply (no restart)';
  }

  function renderModalPresetList() {
    $('modal-presets-list').innerHTML = state.presets
      .map((p) => {
        const cls = p.id === state.editingPresetId ? 'active' : '';
        return `<div class="list-item ${cls}" data-mpid="${escapeHtml(p.id)}"><div class="list-item-title">${escapeHtml(p.name)}</div></div>`;
      })
      .join('');
  }

  function openPresetsModal() {
    const p = activePreset() || state.presets[0];
    if (p) loadPresetIntoForm(p);
    $('presets-modal').classList.remove('hidden');
  }

  let deleteModelConfirmPath = '';
  let deleteModelConfirmTimer = null;

  function renderSettingsGeneral() {
    const s = state.studioSettings || {};
    const mode = s.progressDisplayMode === 'time' ? 'time' : 'animation';
    if ($('s-progress-percent')) $('s-progress-percent').classList.toggle('active', mode === 'animation');
    if ($('s-progress-time')) $('s-progress-time').classList.toggle('active', mode === 'time');
    if ($('s-loops-open')) $('s-loops-open').classList.toggle('active', !state.loopsDefaultCollapsed);
    if ($('s-loops-tidy')) $('s-loops-tidy').classList.toggle('active', Boolean(state.loopsDefaultCollapsed));
    if ($('s-chk-keep-samplers')) $('s-chk-keep-samplers').checked = s.optimizerKeepSamplers !== false;
    if ($('s-chk-tools-enabled')) $('s-chk-tools-enabled').checked = Boolean(s.toolsEnabled);
    if ($('s-chk-auto-approve')) $('s-chk-auto-approve').checked = s.autoApproveTools !== false;
    if ($('s-chk-auto-compact')) $('s-chk-auto-compact').checked = s.autoCompact !== false;
    if ($('s-chk-verify-builds')) $('s-chk-verify-builds').checked = Boolean(s.verifyBuilds);
    if ($('s-num-compact-pct')) $('s-num-compact-pct').value = s.autoCompactThresholdPct || 72;
    const maxR = Math.max(0, Number(s.maxAgentRounds ?? 50));
    if ($('s-num-max-rounds')) $('s-num-max-rounds').value = maxR;
    if ($('s-max-rounds-badge')) $('s-max-rounds-badge').textContent = maxR === 0 ? '∞ Unlimited' : `${maxR} rounds`;
    document.querySelectorAll('[data-s-max-rounds]').forEach((c) => {
      c.classList.toggle('active', Number(c.dataset.sMaxRounds) === maxR);
    });
  }

  function renderSettingsModelsList() {
    if ($('settings-models-dir')) $('settings-models-dir').textContent = state.modelsDir || 'Local models folder';
    const st = state.engineStatus || {};
    const p = activePreset();
    const curPath = (p?.modelPath || '').toLowerCase();
    const isRunning = st.state === 'running' || st.state === 'starting';

    if ($('settings-active-model-name')) {
      $('settings-active-model-name').textContent = isRunning
        ? (st.activeModelName || formatModelDisplayName(p?.modelPath) || 'Loading model...')
        : 'No model loaded (Ejected)';
    }
    if ($('settings-active-model-meta')) {
      const backendTag = st.engineBackend === 'llamacpp' ? 'llama.cpp' : 'RustingStrata';
      $('settings-active-model-meta').textContent = isRunning
        ? `${st.state === 'starting' ? 'Loading' : 'Running'} · ${backendTag} · ${formatCtxShort(p?.ctx || 65536)} · ${String(p?.kv || 'q8').toUpperCase()}`
        : 'VRAM & System RAM released — pick a model below or in the bottom bar to load.';
    }
    if ($('btn-settings-eject-model')) {
      $('btn-settings-eject-model').disabled = !isRunning;
      $('btn-settings-eject-model').textContent = st.state === 'starting' ? 'Cancel & Eject' : 'Eject Model';
    }

    const listEl = $('settings-models-list');
    if (!listEl) return;
    if (!state.models.length) {
      listEl.innerHTML = `<div class="card list-item-sub">No local .gguf models found in your models folder. Click <b>Explore Hub</b> to download one.</div>`;
      return;
    }

    listEl.innerHTML = state.models.map((m) => {
      const gb = (m.sizeBytes / (1024 * 1024 * 1024)).toFixed(2);
      const isActive = (m.path || '').toLowerCase() === curPath;
      const isLoaded = isActive && isRunning;
      const isConfirming = deleteModelConfirmPath.toLowerCase() === (m.path || '').toLowerCase();
      return (
        `<div class="settings-model-card ${isLoaded ? 'active-loaded' : ''}">` +
          `<div class="settings-model-info">` +
            `<div class="settings-model-name">` +
              `<span>${escapeHtml(formatModelDisplayName(m.name || m.path))}</span>` +
              (m.hasMmproj ? `<span class="pill-subtle">Vision</span>` : '') +
              (isLoaded ? `<span class="pill-subtle" style="color:var(--green)">Loaded</span>` : (isActive ? `<span class="pill-subtle">Selected (Ejected)</span>` : '')) +
            `</div>` +
            `<div class="mono-path-text" title="${escapeHtml(m.path)}">${gb} GiB · ${escapeHtml(m.path)}</div>` +
          `</div>` +
          `<div class="settings-model-actions">` +
            (isLoaded
              ? `<button type="button" class="btn btn-secondary btn-xs" data-eject-model="${escapeHtml(m.path)}">Eject</button>`
              : `<button type="button" class="btn btn-primary btn-xs" data-load-model="${escapeHtml(m.path)}">Load</button>`) +
            `<button type="button" class="btn-danger-soft ${isConfirming ? 'confirming' : ''}" data-delete-model="${escapeHtml(m.path)}">${isConfirming ? 'Confirm Delete' : 'Delete'}</button>` +
          `</div>` +
        `</div>`
      );
    }).join('');
  }

  function syncSettingsSamplingFromPreset() {
    const p = activePreset() || state.presets[0];
    if (!p) return;
    if ($('s-sampling-preset-name')) $('s-sampling-preset-name').textContent = p.name || 'Active';
    if ($('s-temp')) $('s-temp').value = p.temperature ?? 0.7;
    if ($('s-topp')) $('s-topp').value = p.topP ?? 0.9;
    if ($('s-topk')) $('s-topk').value = p.topK ?? 20;
    if ($('s-minp')) $('s-minp').value = p.minP ?? 0.05;
    if ($('s-rep')) $('s-rep').value = p.repeatPenalty ?? 1.05;
    if ($('s-pres')) $('s-pres').value = p.presencePenalty ?? 1.3;
    if ($('s-dry')) $('s-dry').value = p.dryMultiplier ?? 0.5;
    if ($('s-maxtok')) $('s-maxtok').value = p.maxTokens ?? 8192;
    if ($('s-thinkbudget')) $('s-thinkbudget').value = p.thinkingBudget ?? 0;
  }

  function switchSettingsTab(tab = 'general') {
    state.activeSettingsTab = tab;
    document.querySelectorAll('.settings-nav-btn[data-settings-tab]').forEach((btn) => {
      btn.classList.toggle('active', btn.dataset.settingsTab === tab);
    });
    ['general', 'models', 'sampling', 'tools'].forEach((name) => {
      const pane = $(`settings-pane-${name}`);
      if (pane) pane.classList.toggle('hidden', name !== tab);
    });
    if (tab === 'general') renderSettingsGeneral();
    else if (tab === 'models') renderSettingsModelsList();
    else if (tab === 'sampling') syncSettingsSamplingFromPreset();
  }

  function openSettingsModal(tab = 'general') {
    $('settings-modal')?.classList.remove('hidden');
    renderSettingsGeneral();
    renderSettingsModelsList();
    syncSettingsSamplingFromPreset();
    switchSettingsTab(tab);
  }

  async function saveStudioSettingsFromUi(source = 'drawer') {
    const disabled = [];
    document.querySelectorAll('.mcp-srv-toggle').forEach((chk) => {
      if (!chk.checked) disabled.push(chk.dataset.srv);
    });
    const disabledSkills = [];
    document.querySelectorAll('.skill-toggle').forEach((chk) => {
      if (!chk.checked) disabledSkills.push(chk.dataset.skill);
    });
    const fromSettings = source === 'settings';
    const rawMaxRounds = parseInt($(fromSettings ? 's-num-max-rounds' : 'num-max-rounds')?.value, 10);
    const maxAgentRounds = Number.isFinite(rawMaxRounds) && rawMaxRounds >= 0 ? rawMaxRounds : 50;
    const compactPctVal = parseInt($(fromSettings ? 's-num-compact-pct' : 'num-compact-pct')?.value, 10) || 72;

    const next = {
      ...state.studioSettings,
      toolsEnabled: $(fromSettings ? 's-chk-tools-enabled' : 'chk-tools-enabled')?.checked ?? true,
      autoApproveTools: $(fromSettings ? 's-chk-auto-approve' : 'chk-auto-approve')?.checked ?? true,
      autoCompact: $(fromSettings ? 's-chk-auto-compact' : 'chk-auto-compact')?.checked ?? true,
      autoCompactThresholdPct: compactPctVal,
      maxAgentRounds,
      verifyBuilds: $(fromSettings ? 's-chk-verify-builds' : 'chk-verify-builds')?.checked ?? Boolean(state.studioSettings?.verifyBuilds),
      progressDisplayMode: state.studioSettings?.progressDisplayMode || 'percent',
      optimizerKeepSamplers: $('s-chk-keep-samplers') ? $('s-chk-keep-samplers').checked : (state.studioSettings?.optimizerKeepSamplers !== false),
      disabledMcpServers: disabled,
      disabledSkills
    };
    state.studioSettings = await rpc('updateStudioSettings', next);
    renderMcpControls();
    renderSettingsGeneral();
    renderContextMeter();
  }

  let hardwarePollInFlight = false;
  async function pollHardware() {
    if (document.hidden || hardwarePollInFlight) return;
    hardwarePollInFlight = true;
    try {
      const hw = await rpc('getHardwareStats');
      $('gpu-name-label').textContent = hw.gpuName.replace('NVIDIA GeForce ', '').replace(' Laptop GPU', '');
      if (hw.vramTotalMb > 0) {
        const pct = Math.min(100, Math.round((hw.vramUsedMb / hw.vramTotalMb) * 100));
        $('vram-text').textContent = `${(hw.vramUsedMb / 1024).toFixed(1)} / ${(hw.vramTotalMb / 1024).toFixed(1)} GiB (${hw.gpuTempC}°C)`;
        $('vram-bar').style.width = `${pct}%`;
      }
      if (hw.ramTotalGb > 0) {
        const pct = Math.min(100, Math.round((hw.ramUsedGb / hw.ramTotalGb) * 100));
        $('ram-text').textContent = `${hw.ramUsedGb.toFixed(1)} / ${hw.ramTotalGb.toFixed(1)} GiB`;
        $('ram-bar').style.width = `${pct}%`;
        const freeGb = Math.max(0, hw.ramTotalGb - hw.ramUsedGb);
        const bar = $('ram-pressure-bar');
        const txt = $('ram-pressure-text');
        if (bar && txt) {
          const isLow = freeGb < 2.0;
          bar.classList.toggle('hidden', !isLow);
          if (isLow) txt.textContent = `Low RAM (${freeGb.toFixed(1)} GB free)`;
        }
      }
    } catch { } finally {
      hardwarePollInFlight = false;
    }
  }

  // Explore Online Models Hub (outer scope so handleHostMessage can call handlers directly)
  let exploreSearchSeq = 0;
  let exploreDetailSeq = 0;
  let exploreSearchTimer = null;

  function handleLlamaInstallEvent(data) {
    if (!data) return;
    const bar = $('llama-install-bar');
    if (bar) bar.classList.remove('hidden');
    if ($('llama-install-stage')) $('llama-install-stage').textContent = data.stage || 'Installing llama.cpp...';
    const pct = Math.max(0, Math.min(100, Math.round(data.pct || 0)));
    if ($('llama-install-pct')) $('llama-install-pct').textContent = `${pct}%`;
    if ($('llama-install-fill')) $('llama-install-fill').style.width = `${pct}%`;
    if (data.done) {
      state.explore.installingLlama = false;
      if (data.ok) {
        state.explore.llamaInstalled = true;
        renderExploreCapabilities();
        showToast('Universal llama.cpp engine installed and ready!');
        setTimeout(() => $('llama-install-bar')?.classList.add('hidden'), 2500);
      }
    }
  }

  function renderExploreCapabilities() {
    const pill = $('llama-status-pill');
    const btn = $('btn-install-llamacpp');
    if (!pill || !btn) return;
    if (state.explore.llamaInstalled) {
      pill.textContent = 'llama.cpp: Ready';
      pill.style.color = '#86efac';
      btn.classList.add('hidden');
    } else {
      pill.textContent = 'llama.cpp: Not Installed';
      pill.style.color = '#fcd34d';
      btn.classList.remove('hidden');
      btn.disabled = state.explore.installingLlama;
      btn.textContent = state.explore.installingLlama ? 'Installing...' : 'Install llama.cpp';
    }
  }

  function renderExploreDownloadsBar() {
    const bar = $('explore-downloads-bar');
    if (!bar) return;
    const items = Array.from(state.explore.downloads.values());
    if (!items.length) {
      bar.classList.add('hidden');
      bar.innerHTML = '';
      return;
    }
    bar.classList.remove('hidden');
    bar.innerHTML = items.map((d) => {
      const dlGb = ((d.downloadedBytes || 0) / 1073741824).toFixed(2);
      const totGb = d.totalBytes ? (d.totalBytes / 1073741824).toFixed(2) : '?';
      const isDone = d.status === 'done';
      const isErr = d.status === 'error' || d.status === 'cancelled';
      const pct = isDone ? 100 : Math.max(0, Math.min(99, Math.round(d.pct || 0)));
      const actions = isDone
        ? `<button type="button" class="btn btn-primary btn-xs" data-use-downloaded="${escapeHtml(d.savedPath || '')}" data-use-repo="${escapeHtml(d.repoId)}" data-use-quant="${escapeHtml(d.quantLabel || '')}" data-use-backend="${escapeHtml(d.engineBackend || 'llamacpp')}">Create Preset &amp; Auto-Optimize</button>`
        : (isErr
          ? `<button type="button" class="btn btn-ghost btn-xs" data-dismiss-dl="${escapeHtml(d.downloadId)}">Dismiss</button>`
          : `<button type="button" class="btn btn-danger btn-xs" data-cancel-dl="${escapeHtml(d.downloadId)}">Cancel</button>`);
      const statusTxt = isDone
        ? `Ready (${dlGb} GB) — ${d.currentFile || ''}`
        : (d.status === 'error' ? `Failed: ${d.error || 'Error'}` : (d.status === 'cancelled' ? 'Cancelled' : `${dlGb} / ${totGb} GB · ${d.speedMbps || 0} MB/s · file ${d.fileIndex || 1}/${d.fileCount || 1}`));
      return (
        `<div>` +
          `<div class="explore-dl-row">` +
            `<span><strong>${escapeHtml(d.repoId)}</strong> · <code>${escapeHtml(d.quantLabel || 'GGUF')}</code> — ${escapeHtml(statusTxt)}</span>` +
            `<div class="row-gap-xs">${actions}</div>` +
          `</div>` +
          `<div class="optimize-track" style="margin-top:5px"><div class="optimize-fill" style="width:${pct}%"></div></div>` +
        `</div>`
      );
    }).join('');
  }

  function getAvatarMeta(author, repoId) {
    const a = String(author || '').toLowerCase();
    const full = String(repoId || '').toLowerCase();
    let cls = '';
    if (a.includes('unsloth')) cls = 'org-unsloth';
    else if (full.includes('qwen')) cls = 'org-qwen';
    else if (a.includes('google') || full.includes('gemma')) cls = 'org-google';
    else if (a.includes('deepseek') || full.includes('deepseek')) cls = 'org-deepseek';
    else if (a.includes('mistral') || full.includes('devstral')) cls = 'org-mistral';
    const ch = (author || repoId || 'M').replace(/[^a-zA-Z0-9]/g, '').slice(0, 2).toUpperCase() || 'GG';
    return { cls, ch };
  }

  function activateDownloadedOrLocalModel(savedPath, repoId, quantLabel) {
    const repoName = (repoId || 'Model').split('/').pop();
    $('explore-models-modal').classList.add('hidden');
    const cur = activePreset() || state.presets[0];
    const existing = state.presets.find((p) => p.modelPath && p.modelPath.toLowerCase() === savedPath.toLowerCase());
    if (existing) {
      openPresetsModal(existing.id);
      $('btn-preset-optimize')?.click();
      return;
    }
    const draft = {
      ...cur,
      id: `preset-${Date.now()}`,
      name: `${repoName} (${quantLabel || 'GGUF'})`,
      description: `From ${repoId}`,
      engineBackend: 'auto',
      modelPath: savedPath
    };
    rpc('savePreset', draft).then((saveRes) => {
      state.presets = saveRes.presets;
      renderPresetsSidebar();
      openPresetsModal(saveRes.saved.id);
      $('btn-preset-optimize')?.click();
    }).catch((err) => showToast(`Preset error: ${err.message}`));
  }

  function handleModelDownloadEvent(data) {
    if (!data?.downloadId) return;
    state.explore.downloads.set(data.downloadId, data);
    renderExploreDownloadsBar();
    if (data.status === 'done') {
      rpc('scanModels').then((models) => {
        state.models = models || [];
        populateModelSelect($('p-model')?.value);
        renderPresetsSidebar();
        if (state.explore.selectedRepo === data.repoId) {
          selectExploreModel(data.repoId);
        }
      }).catch(() => {});
      showToast(`Downloaded ${data.repoId} (${data.quantLabel}) — ready to Create Preset & Auto-Optimize!`);
    } else if (data.status === 'error') {
      showToast(`Download error: ${data.error || 'Failed'}`);
    }
  }

  function renderMiniFitBar(sizeGb, hardware) {
    const vramGb = hardware?.vramGb ?? 0;
    const ramGb = hardware?.ramTotalGb ?? 16.0;
    const totalGb = Math.max(1, vramGb + ramGb);
    const sz = Math.max(0, Number(sizeGb) || 0);
    const gpuUsed = Math.min(sz, vramGb);
    const ramUsed = Math.max(0, sz - vramGb);
    const gpuPct = Math.min(100, Math.round((gpuUsed / totalGb) * 100));
    const ramPct = Math.min(100 - gpuPct, Math.round((ramUsed / totalGb) * 100));
    const tip = vramGb < 1.5
      ? `${sz} GB in ${ramGb} GB System RAM`
      : (ramUsed <= 0.1 ? `${sz} GB in ${vramGb} GB VRAM` : `${gpuUsed.toFixed(1)} GB VRAM + ${ramUsed.toFixed(1)} GB RAM`);
    return (
      `<div class="lm-mini-fit" title="${escapeHtml(tip)}">` +
        (gpuPct > 0 ? `<div class="lm-vram-fill-gpu" style="width:${gpuPct}%"></div>` : '') +
        (ramPct > 0 ? `<div class="lm-vram-fill-ram" style="width:${ramPct}%"></div>` : '') +
      `</div>`
    );
  }

  function isModelFittingPc(m) {
    return m?.fitTier === 'recommended' || m?.fitTier === 'fits_gpu' || m?.fitTier === 'hybrid';
  }

  function getVisibleExploreModels() {
    let models = [...(state.explore.models || [])];
    if (state.explore.fitsOnly && state.explore.category !== 'recommended') {
      models = models.filter(isModelFittingPc);
    }
    const sort = $('explore-sort')?.value || 'downloads';
    if (sort === 'best_pc') {
      const tierWeight = (t) => (t === 'recommended' ? 3 : (t === 'fits_gpu' ? 2 : (t === 'hybrid' ? 1 : 0)));
      models.sort((a, b) => {
        const fitDiff = Number(isModelFittingPc(b)) - Number(isModelFittingPc(a));
        if (fitDiff !== 0) return fitDiff;
        const iqDiff = (b.effectiveIq || 0) - (a.effectiveIq || 0);
        if (iqDiff !== 0) return iqDiff;
        const spdDiff = (b.estTokMax || 0) - (a.estTokMax || 0);
        if (spdDiff !== 0) return spdDiff;
        return tierWeight(b.fitTier) - tierWeight(a.fitTier);
      });
    } else if (sort === 'fastest') {
      models.sort((a, b) => {
        const fitDiff = Number(isModelFittingPc(b)) - Number(isModelFittingPc(a));
        if (fitDiff !== 0) return fitDiff;
        const spdDiff = (b.estTokMax || 0) - (a.estTokMax || 0);
        if (spdDiff !== 0) return spdDiff;
        return (b.effectiveIq || 0) - (a.effectiveIq || 0);
      });
    }
    return models;
  }

  function renderExploreModelsList() {
    const list = $('explore-models-list');
    if (!list) return;
    const models = getVisibleExploreModels();
    if (!models.length) {
      list.innerHTML = state.explore.fitsOnly && (state.explore.models || []).length > 0
        ? `<div class="explore-quants-empty">No models in this view fit your PC's GPU + RAM.<br/>Turn off <strong>✓ Fits My PC Only</strong> or switch to <strong>★ Recommended for PC</strong>.</div>`
        : `<div class="explore-quants-empty">No GGUF repositories matched that search.<br/>Try <code>Qwen3</code>, <code>Gemma-3</code>, <code>DeepSeek-R1</code>, or <code>Devstral</code>.</div>`;
      return;
    }
    list.innerHTML = models.map((m) => {
      const active = state.explore.selectedRepo === m.repoId ? ' active' : '';
      const av = getAvatarMeta(m.author, m.repoId);
      const backendLabel = m.engineBackend === 'rustingstrata' ? 'RustingStrata' : 'llama.cpp';
      const caps = Array.isArray(m.capabilities) ? m.capabilities : [];
      const dlStat = m.downloads ? `↓ ${fmtK(m.downloads)}` : '';
      const lkStat = m.likes ? `★ ${fmtK(m.likes)}` : '';
      const metaStats = [dlStat, lkStat].filter(Boolean).join(' · ');
      const fitBarHtml = m.estSizeGb ? renderMiniFitBar(m.estSizeGb, state.explore.hardware) : '';
      return (
        `<div class="lm-model-row${active}" data-explore-repo="${escapeHtml(m.repoId)}">` +
          `<div class="lm-avatar ${av.cls}">${escapeHtml(av.ch)}</div>` +
          `<div class="lm-row-body">` +
            `<div class="lm-row-top">` +
              `<span class="lm-row-title">${escapeHtml(m.title || m.repoId)}</span>` +
              `<span class="lm-fit-pill fit-${escapeHtml(m.fitTier || 'hybrid')}">${escapeHtml(m.fitLabel || 'Check Quants')}</span>` +
            `</div>` +
            `<div class="lm-row-sub">${escapeHtml(m.repoId)}${metaStats ? ` · ${escapeHtml(metaStats)}` : ''}</div>` +
            (m.summary ? `<div class="lm-row-desc">${escapeHtml(m.summary)}</div>` : '') +
            fitBarHtml +
            `<div class="lm-row-meta">` +
              `<div class="lm-cap-row">` +
                `<span class="backend-badge">${escapeHtml(backendLabel)}</span>` +
                (m.effectiveIq ? `<span class="lm-iq-pill iq-${escapeHtml(m.iqTier || 'mid')} tabular" title="Effective intelligence after quantization (${m.quantRetentionPct || 95}% retained)">IQ ${escapeHtml(String(m.effectiveIq))}${m.recommendedQuant ? ` · ${escapeHtml(m.recommendedQuant)}` : ''}</span>` : '') +
                (m.estTokLabel ? `<span class="lm-speed-pill speed-${escapeHtml(m.speedTier || 'good')} tabular">${escapeHtml(m.estTokLabel)}</span>` : '') +
                caps.map((c) => `<span class="lm-cap-tag${c === 'Abliterated' ? ' cap-abliterated' : ''}">${escapeHtml(c)}</span>`).join('') +
              `</div>` +
            `</div>` +
          `</div>` +
        `</div>`
      );
    }).join('');
  }

  function renderVramMeterHtml(quant, hardware) {
    const vramGb = hardware?.vramGb ?? 0;
    const ramGb = hardware?.ramTotalGb ?? 16.0;
    const totalGb = vramGb + ramGb;
    const sz = quant.sizeGb || 0;
    const gpuUsed = Math.min(sz, vramGb);
    const ramUsed = Math.max(0, sz - vramGb);
    const gpuPct = Math.min(100, Math.round((gpuUsed / Math.max(1, totalGb)) * 100));
    const ramPct = Math.min(100 - gpuPct, Math.round((ramUsed / Math.max(1, totalGb)) * 100));
    const modeText = vramGb < 1.5
      ? `${sz} GB loaded into ${ramGb} GB System RAM (CPU mode)`
      : (ramUsed <= 0.1
        ? `${sz} GB fits 100% in ${vramGb} GB VRAM`
        : `${gpuUsed.toFixed(1)} GB in VRAM + ${ramUsed.toFixed(1)} GB offloaded to RAM`);
    const hwLabel = vramGb < 1.5
      ? `${hardware?.gpuName || 'CPU'} (${ramGb} GB RAM)`
      : `${hardware?.gpuName || 'GPU'} (${vramGb} GB + ${ramGb} GB RAM)`;
    return (
      `<div class="lm-vram-meter">` +
        `<div class="lm-vram-track">` +
          (gpuPct > 0 ? `<div class="lm-vram-fill-gpu" style="width:${gpuPct}%"></div>` : '') +
          (ramPct > 0 ? `<div class="lm-vram-fill-ram" style="width:${ramPct}%"></div>` : '') +
        `</div>` +
        `<div class="lm-vram-caption">` +
          `<span>${escapeHtml(modeText)}</span>` +
          `<span class="tabular">${escapeHtml(hwLabel)}</span>` +
        `</div>` +
      `</div>`
    );
  }

  function renderExploreQuantsPanel() {
    const panel = $('explore-quants-panel');
    const data = state.explore.quantsData;
    if (!panel || !data) return;
    const quants = Array.isArray(data.quants) ? data.quants : [];
    if (!quants.length) {
      panel.innerHTML = `<div class="explore-quants-empty">No downloadable <code>.gguf</code> files found in <strong>${escapeHtml(data.repoId)}</strong>.</div>`;
      return;
    }

    const bestIdx = Math.max(0, quants.findIndex((q) => q.isBestPick));
    const selIdx = Math.min(quants.length - 1, Math.max(0, state.explore.selectedQuantIdx ?? bestIdx));
    const heroQ = quants[selIdx];

    const av = getAvatarMeta(data.author, data.repoId);
    const caps = Array.isArray(data.capabilities) ? data.capabilities : [];
    const backendLabel = data.engineBackend === 'rustingstrata' ? 'RustingStrata Native' : 'llama.cpp Universal';

    const headerHtml =
      `<div class="lm-detail-header">` +
        `<div class="lm-detail-id">` +
          `<div class="lm-avatar ${av.cls}">${escapeHtml(av.ch)}</div>` +
          `<div style="min-width:0">` +
            `<div class="lm-detail-title">${escapeHtml(data.title || data.repoId)}</div>` +
            `<div class="lm-detail-repo">${escapeHtml(data.repoId)} · <button type="button" class="link-btn" data-open-hf="${escapeHtml(data.repoId)}">View on Hugging Face ↗</button></div>` +
            `<div class="lm-cap-row" style="margin-top:6px">` +
              `<span class="backend-badge">${escapeHtml(backendLabel)}</span>` +
              caps.map((c) => `<span class="lm-cap-tag${c === 'Abliterated' ? ' cap-abliterated' : ''}">${escapeHtml(c)}</span>`).join('') +
            `</div>` +
          `</div>` +
        `</div>` +
      `</div>`;

    const warnHtml = (data.engineBackend === 'llamacpp' && !state.explore.llamaInstalled)
      ? `<div class="explore-rec-banner" style="padding:8px 11px;border-color:rgba(251,191,36,0.4);background:rgba(251,191,36,0.08)">` +
          `<div class="explore-rec-text" style="color:#fde68a">This model architecture uses <strong>llama.cpp</strong>. Click <strong>Install llama.cpp</strong> in the top-right corner once to run it locally.</div>` +
        `</div>`
      : '';

    const mmHtml = data.mmprojFile
      ? `<label class="row-gap-xs" style="font-size:11.5px;color:var(--muted);cursor:pointer">` +
          `<input id="chk-include-mmproj" type="checkbox" checked /> Include Vision projector (<code>${escapeHtml(data.mmprojFile.split('/').pop())}</code>)` +
        `</label>`
      : '';

    const heroToneCls = heroQ.fitTier === 'too_large'
      ? ' fit-danger'
      : (heroQ.fitTier === 'tight' || heroQ.fitTier === 'hybrid' ? ' fit-warn' : '');
    const kickerHtml = heroQ.isBestPick
      ? `<div class="lm-hero-kicker">★ Best Quant for Your Machine</div>`
      : `<div class="lm-hero-kicker" style="color:#93c5fd">Machine Fit Preview ${bestIdx !== selIdx ? `· <button type="button" class="link-btn" data-select-quant="${bestIdx}">Jump to Best Pick (${escapeHtml(quants[bestIdx].quantLabel)})</button>` : ''}</div>`;

    const heroAction = heroQ.isInstalled
      ? `<button type="button" class="btn btn-primary btn-sm" data-use-installed="${escapeHtml(heroQ.installedPath)}">Use Installed Model</button>`
      : `<button type="button" class="btn btn-primary btn-sm" data-download-quant="${selIdx}">Download (${heroQ.sizeGb} GB)</button>`;

    const heroHtml =
      `<div class="lm-hero-quant${heroToneCls}">` +
        `<div class="lm-hero-top">` +
          `<div>` +
            kickerHtml +
            `<div style="display:flex;align-items:center;gap:8px;margin-top:2px;flex-wrap:wrap">` +
              `<span class="quant-name" style="font-size:13.5px">${escapeHtml(heroQ.quantLabel)}</span>` +
              `<span class="lm-fit-pill fit-${escapeHtml(heroQ.fitTier)}">${escapeHtml(heroQ.fitLabel)}</span>` +
              (heroQ.effectiveIq ? `<span class="lm-iq-pill iq-${escapeHtml(heroQ.iqTier || 'mid')} tabular">IQ ${escapeHtml(String(heroQ.effectiveIq))} (${escapeHtml(String(heroQ.quantRetentionPct))}% kept)</span>` : '') +
              (heroQ.estTokLabel ? `<span class="lm-speed-pill speed-${escapeHtml(heroQ.speedTier || 'good')} tabular">⚡ ${escapeHtml(heroQ.estTokLabel)}</span>` : '') +
              `<span class="pill-subtle tabular">${heroQ.sizeGb} GB</span>` +
            `</div>` +
          `</div>` +
          heroAction +
        `</div>` +
        renderVramMeterHtml(heroQ, data.hardware) +
        `<div class="list-item-sub" style="color:#cbd5e1">${escapeHtml(heroQ.fitExplanation || '')}</div>` +
        mmHtml +
      `</div>`;

    const rowsHtml = quants.map((q, idx) => {
      const btn = q.isInstalled
        ? `<button type="button" class="btn btn-secondary btn-xs" data-use-installed="${escapeHtml(q.installedPath)}">Use Installed</button>`
        : `<button type="button" class="btn ${q.isBestPick ? 'btn-primary' : 'btn-secondary'} btn-xs" data-download-quant="${idx}">Download</button>`;
      const selCls = idx === selIdx ? ' selected' : '';
      const bestCls = q.isBestPick ? ' best-pick' : '';
      return (
        `<div class="lm-quant-row${bestCls}${selCls}" data-select-quant="${idx}">` +
          `<div class="lm-quant-info">` +
            `<div style="display:flex;align-items:center;gap:6px">` +
              `<span class="quant-name">${escapeHtml(q.quantLabel)}</span>` +
              (q.shardCount > 1 ? `<span class="pill-subtle tabular">${q.shardCount} shards</span>` : '') +
              (q.isInstalled ? `<span class="lm-fit-pill fit-recommended">Installed</span>` : '') +
            `</div>` +
            `<div class="lm-quant-sub">${escapeHtml(q.quantHint || '')} · ${escapeHtml(q.fitExplanation || '')}</div>` +
            renderMiniFitBar(q.sizeGb, data.hardware) +
          `</div>` +
          `<div class="lm-quant-right">` +
            (q.effectiveIq ? `<span class="lm-iq-pill iq-${escapeHtml(q.iqTier || 'mid')} tabular" title="${escapeHtml(String(q.quantRetentionPct))}% base intelligence retained">IQ ${escapeHtml(String(q.effectiveIq))}</span>` : '') +
            (q.estTokLabel ? `<span class="lm-speed-pill speed-${escapeHtml(q.speedTier || 'good')} tabular">${escapeHtml(q.estTokLabel)}</span>` : '') +
            `<span class="lm-fit-pill fit-${escapeHtml(q.fitTier)}">${escapeHtml(q.fitLabel)}</span>` +
            `<span class="pill-subtle tabular">${q.sizeGb} GB</span>` +
            btn +
          `</div>` +
        `</div>`
      );
    }).join('');

    panel.innerHTML = headerHtml + warnHtml + heroHtml + `<div class="section-head" style="margin:2px 0 -4px"><span class="section-label">ALL QUANTIZATIONS (${quants.length}) — click any row to inspect fit</span></div><div class="lm-quant-list">${rowsHtml}</div>`;
  }

  async function selectExploreModel(repoId) {
    const seq = ++exploreDetailSeq;
    state.explore.selectedRepo = repoId;
    renderExploreModelsList();
    const panel = $('explore-quants-panel');
    if (!panel) return;
    panel.innerHTML = `<div class="lm-skeleton-card"></div><div class="lm-skeleton-card"></div><div class="lm-skeleton-card"></div>`;
    try {
      const data = await rpc('getOnlineModelFiles', { repoId });
      if (seq !== exploreDetailSeq) return;
      state.explore.quantsData = data;
      const quants = Array.isArray(data?.quants) ? data.quants : [];
      const bestIdx = quants.findIndex((q) => q.isBestPick);
      const repQuant = bestIdx >= 0 ? quants[bestIdx] : quants[0];
      if (repQuant) {
        const listModel = state.explore.models.find((m) => m.repoId === repoId);
        if (listModel) {
          listModel.fitTier = repQuant.fitTier;
          listModel.fitLabel = repQuant.fitLabel;
          listModel.estSizeGb = repQuant.sizeGb;
          listModel.estTokLabel = repQuant.estTokLabel;
          listModel.speedTier = repQuant.speedTier;
          listModel.effectiveIq = repQuant.effectiveIq;
          listModel.quantRetentionPct = repQuant.quantRetentionPct;
          listModel.iqTier = repQuant.iqTier;
          listModel.recommendedQuant = repQuant.quantLabel;
          renderExploreModelsList();
        }
      }
      state.explore.selectedQuantIdx = bestIdx >= 0 ? bestIdx : 0;
      renderExploreQuantsPanel();
    } catch (err) {
      if (seq !== exploreDetailSeq) return;
      panel.innerHTML = `<div class="explore-quants-empty">Error loading files: ${escapeHtml(err.message)}</div>`;
    }
  }

  async function loadExploreModels(query = '', category = state.explore.category) {
    const seq = ++exploreSearchSeq;
    state.explore.category = category || 'popular';
    document.querySelectorAll('[data-explore-cat]').forEach((el) => {
      el.classList.toggle('active', el.dataset.exploreCat === state.explore.category);
    });
    const sort = $('explore-sort')?.value || 'downloads';
    const clearBtn = $('btn-explore-clear');
    if (clearBtn) clearBtn.classList.toggle('hidden', !query);

    const list = $('explore-models-list');
    if (list) list.innerHTML = `<div class="lm-skeleton-card"></div><div class="lm-skeleton-card"></div><div class="lm-skeleton-card"></div><div class="lm-skeleton-card"></div>`;
    try {
      const [caps, res] = await Promise.all([
        rpc('getEngineCapabilities'),
        rpc('searchOnlineModels', { query, category: state.explore.category, sort })
      ]);
      if (seq !== exploreSearchSeq) return;
      state.explore.llamaInstalled = Boolean(caps?.llamaCppInstalled);
      renderExploreCapabilities();
      if (res?.hardware) {
        state.explore.hardware = res.hardware;
        if ($('explore-hw-pill')) {
          $('explore-hw-pill').textContent = res.hardware.vramGb >= 1.5
            ? `${res.hardware.gpuName} · ${res.hardware.vramGb} GB VRAM · ${res.hardware.ramTotalGb} GB RAM`
            : `${res.hardware.gpuName} · ${res.hardware.ramTotalGb} GB RAM`;
        }
        if ($('explore-rec-title')) $('explore-rec-title').textContent = res.hardware.notificationTitle || 'Hardware Compatibility';
        if ($('explore-rec-body')) $('explore-rec-body').textContent = res.hardware.notificationBody || res.hardware.sweetSpotText || '';
      }
      state.explore.models = Array.isArray(res?.models) ? res.models : [];
      renderExploreModelsList();
      const visibleModels = getVisibleExploreModels();
      if (visibleModels.length && (!state.explore.selectedRepo || !visibleModels.some((m) => m.repoId === state.explore.selectedRepo))) {
        selectExploreModel(visibleModels[0].repoId);
      } else if (!visibleModels.length) {
        const panel = $('explore-quants-panel');
        if (panel) panel.innerHTML = `<div class="explore-quants-empty">No fitting models to preview here.</div>`;
      }
    } catch (err) {
      if (seq !== exploreSearchSeq) return;
      if (list) list.innerHTML = `<div class="explore-quants-empty">Search error: ${escapeHtml(err.message)}</div>`;
    }
  }

  async function openExploreModal() {
    $('explore-models-modal').classList.remove('hidden');
    renderExploreDownloadsBar();
    await loadExploreModels($('explore-search-input')?.value.trim() || '', state.explore.category);
    setTimeout(() => $('explore-search-input')?.focus(), 60);
  }

  function bindEvents() {
    $('btn-toggle-sidebar').onclick = () => $('sidebar').classList.toggle('collapsed');
    $('btn-toggle-loops').onclick = () => {
      state.loopsDefaultCollapsed = !state.loopsDefaultCollapsed;
      state.turnLoopOpen.clear();
      localStorage.setItem('strata_loops_mode', state.loopsDefaultCollapsed ? 'tidy' : 'open');
      renderLoopModeButton();
      renderSettingsGeneral();
      const chat = activeChat();
      if (chat) {
        document.querySelectorAll('#messages-list .assistant-turn').forEach((turnEl) => {
          const midx = Number(turnEl.dataset.midx);
          const m = chat.messages[midx];
          if (!m) return;
          syncAssistantTurnDom(turnEl, m, midx, state.isStreaming && m === state.activeAssistantMsg);
        });
      }
      showToast(state.loopsDefaultCollapsed ? 'Thinking loops set to Tidy (collapsed)' : 'Thinking loops set to Open');
    };
    $('btn-new-chat').onclick = () => createNewChat('auto');
    if ($('btn-new-project-chat')) $('btn-new-project-chat').onclick = () => createNewChat('project');
    if ($('btn-new-scratch-chat')) $('btn-new-scratch-chat').onclick = () => createNewChat('scratch');

    const vp = $('messages-viewport');
    vp.addEventListener('wheel', (e) => {
      if (e.deltaY < 0) {
        const innerBody = e.target.closest('.step-body');
        const innerCanScrollUp = innerBody && innerBody.scrollTop > 0 && innerBody.scrollHeight > innerBody.clientHeight;
        if (!innerCanScrollUp) {
          state.autoFollow = false;
          updateScrollBottomButton();
        }
      }
    }, { passive: true });
    vp.addEventListener('scroll', () => {
      if (state.isProgrammaticScroll) return;
      const dist = vp.scrollHeight - vp.scrollTop - vp.clientHeight;
      state.autoFollow = dist < 44;
      updateScrollBottomButton();
    });
    $('btn-scroll-bottom').onclick = () => {
      state.autoFollow = true;
      scrollViewportToBottom(true);
    };

    $('sidebar-preset-select').onchange = async (e) => {
      const val = e.target.value;
      const p = activePreset() || state.presets[0];
      if (val === '__explore__') {
        e.target.value = p?.modelPath || '';
        openExploreModal();
        return;
      }
      if (!val || !p || val.toLowerCase() === (p.modelPath || '').toLowerCase()) {
        return;
      }
      try {
        const updated = { ...p, modelPath: val, engineBackend: 'auto' };
        const saveRes = await rpc('savePreset', updated);
        state.presets = saveRes.presets || state.presets;
        state.activePresetId = saveRes.saved?.id || p.id;
        await rpc('applyPreset', { id: state.activePresetId, forceRestart: true });
        renderPresetsSidebar();
        renderContextMeter();
        showToast(`Switching model to ${formatModelDisplayName(val)}…`);
      } catch (err) {
        renderPresetsSidebar();
        showToast(`Model switch failed: ${err.message}`);
      }
    };

    document.querySelectorAll('.effort-pill').forEach((btn) => {
      btn.onclick = async () => {
        const p = activePreset();
        if (!p) return;
        p.reasoningEffort = btn.dataset.effort;
        await rpc('savePreset', p);
        await rpc('applyPreset', { id: p.id, forceRestart: false });
        renderPresetsSidebar();
        showToast(`Thinking effort set to ${btn.dataset.effort}`);
      };
    });

    // Context Compact & MCP Drawer
    $('btn-compact-now').onclick = async () => {
      const chat = activeChat();
      if (!chat || state.isStreaming) return;
      try {
        await compactChatHistory(chat, activePreset(), activeProjectForChat(), null, false);
      } catch (err) {
        showToast(err.message);
      }
    };

    const openMcp = () => {
      $('mcp-drawer').classList.remove('hidden');
      renderMcpControls();
    };
    $('btn-open-mcp').onclick = openMcp;
    if ($('composer-tools-badge')) $('composer-tools-badge').onclick = openMcp;
    if ($('ctx-pill')) $('ctx-pill').onclick = openMcp;
    $('btn-close-mcp').onclick = () => $('mcp-drawer').classList.add('hidden');
    if ($('drawer-ctx-slider')) {
      $('drawer-ctx-slider').addEventListener('input', (e) => {
        const val = parseInt(e.target.value, 10) || 65536;
        const lbl = $('drawer-ctx-label');
        if (lbl) lbl.textContent = formatCtxShort(val);
        document.querySelectorAll('.chip-xs[data-drawer-ctx-snap]').forEach((btn) => {
          btn.classList.toggle('active', parseInt(btn.dataset.drawerCtxSnap, 10) === val);
        });
      });
    }
    document.querySelectorAll('.chip-xs[data-drawer-ctx-snap]').forEach((btn) => {
      btn.onclick = () => {
        const val = parseInt(btn.dataset.drawerCtxSnap, 10) || 65536;
        if ($('drawer-ctx-slider')) $('drawer-ctx-slider').value = String(val);
        if ($('drawer-ctx-label')) $('drawer-ctx-label').textContent = formatCtxShort(val);
        document.querySelectorAll('.chip-xs[data-drawer-ctx-snap]').forEach((b) => {
          b.classList.toggle('active', b === btn);
        });
      };
    });
    if ($('btn-drawer-apply-ctx')) {
      $('btn-drawer-apply-ctx').onclick = async () => {
        const p = activePreset();
        if (!p) return;
        const nextCtx = parseInt($('drawer-ctx-slider')?.value, 10) || 65536;
        if (p.ctx === nextCtx) {
          showToast(`Context already set to ${formatCtxShort(nextCtx)}`);
          return;
        }
        try {
          const updated = { ...p, ctx: nextCtx };
          const saveRes = await rpc('savePreset', updated);
          state.presets = saveRes.presets;
          await rpc('applyPreset', { id: updated.id, forceRestart: true });
          renderPresetsSidebar();
          renderContextMeter();
          showToast(`Context updated to ${formatCtxShort(nextCtx)} — restarting engine...`);
        } catch (err) {
          showToast(err.message);
        }
      };
    }
    $('btn-mcp-reload').onclick = async () => {
      showToast('Reloading MCP servers...');
      state.mcpServers = await rpc('reloadMcp');
      renderMcpControls();
      showToast('MCP servers reloaded');
    };
    $('chk-tools-enabled').onchange = saveStudioSettingsFromUi;
    $('chk-auto-approve').onchange = saveStudioSettingsFromUi;
    $('chk-auto-compact').onchange = saveStudioSettingsFromUi;
    if ($('chk-verify-builds')) $('chk-verify-builds').onchange = saveStudioSettingsFromUi;
    $('num-compact-pct').onchange = saveStudioSettingsFromUi;
    if ($('num-max-rounds')) {
      $('num-max-rounds').oninput = () => {
        const raw = parseInt($('num-max-rounds').value, 10);
        const val = Number.isFinite(raw) && raw >= 0 ? raw : 50;
        if ($('max-rounds-badge')) $('max-rounds-badge').textContent = val === 0 ? '∞ Unlimited' : `${val} rounds`;
        document.querySelectorAll('[data-max-rounds]').forEach((c) => {
          c.classList.toggle('active', Number(c.dataset.maxRounds) === val);
        });
      };
      $('num-max-rounds').onchange = async () => {
        await saveStudioSettingsFromUi();
        const v = Number(state.studioSettings?.maxAgentRounds ?? 50);
        showToast(v === 0 ? 'Max agent rounds set to Unlimited' : `Max agent rounds set to ${v}`);
      };
    }
    document.querySelectorAll('[data-max-rounds]').forEach((chip) => {
      chip.onclick = async () => {
        if ($('num-max-rounds')) $('num-max-rounds').value = chip.dataset.maxRounds;
        await saveStudioSettingsFromUi();
        const v = Number(state.studioSettings?.maxAgentRounds ?? 50);
        showToast(v === 0 ? 'Max agent rounds set to Unlimited' : `Max agent rounds set to ${v}`);
      };
    });
    $('mcp-servers-list').onchange = (e) => {
      if (e.target.classList.contains('mcp-srv-toggle')) saveStudioSettingsFromUi();
    };
    if ($('mcp-skills-list')) {
      $('mcp-skills-list').onchange = (e) => {
        if (e.target.classList.contains('skill-toggle')) saveStudioSettingsFromUi();
      };
    }
    if ($('btn-reload-skills')) {
      $('btn-reload-skills').onclick = async () => {
        state.skills = await rpc('reloadSkills');
        renderSkillsList();
        showToast(`Reloaded ${state.skills.length} coding skill(s)`);
      };
    }
    if ($('btn-open-skills')) {
      $('btn-open-skills').onclick = () => rpc('openSkillsFolder');
    }
    if ($('btn-clean-browsers')) {
      $('btn-clean-browsers').onclick = async () => {
        try {
          const res = await rpc('cleanupOrphanBrowsers');
          await pollHardware();
          showToast(res?.killed > 0
            ? `Cleaned ${res.killed} leaked test browser process(es)`
            : 'No leaked test browsers found');
        } catch (err) {
          showToast(`Cleanup error: ${err.message}`);
        }
      };
    }

    if ($('composer-verify-badge')) {
      $('composer-verify-badge').onclick = async () => {
        const next = {
          ...state.studioSettings,
          verifyBuilds: !state.studioSettings?.verifyBuilds
        };
        state.studioSettings = await rpc('updateStudioSettings', next);
        renderMcpControls();
        showToast(state.studioSettings.verifyBuilds ? 'Verify Builds Gate ON' : 'Verify Builds Gate OFF');
      };
    }

    if ($('composer-rules-badge')) {
      $('composer-rules-badge').onclick = async () => {
        const proj = activeProjectForChat();
        const folderPath = proj?.folderPath || state.defaultWorkspaceDir || '';
        try {
          state.strataRules = await rpc('createStrataRules', { folderPath });
          renderComposerBadges();
          if (!$('mcp-drawer')?.classList.contains('hidden')) {
            renderSkillsList();
          }
          showToast(`Opened ${state.strataRules.path}`);
        } catch (err) {
          showToast(err.message);
        }
      };
    }

    if ($('composer-workflows-btn')) {
      $('composer-workflows-btn').onclick = () => {
        $('mcp-drawer')?.classList.add('hidden');
        renderWorkflowsModalList();
        $('workflows-modal').classList.remove('hidden');
      };
    }
    $('btn-close-workflows').onclick = () => $('workflows-modal').classList.add('hidden');
    $('btn-wf-add').onclick = async () => {
      const slash = $('wf-slash').value.trim().replace(/^\/+/, '').replace(/\s+/g, '-').toLowerCase();
      const title = $('wf-title').value.trim() || slash;
      const prompt = $('wf-prompt').value.trim();
      const scope = $('wf-scope').value;
      if (!slash || !prompt) {
        showToast('Enter a slash command name and prompt template.');
        return;
      }
      const wf = { id: `wf-${Date.now()}`, slash, title, prompt, scope };
      if (scope === 'project') {
        const proj = activeProjectForChat();
        if (!proj) { showToast('Select a project first.'); return; }
        proj.workflows = Array.isArray(proj.workflows) ? proj.workflows : [];
        proj.workflows.push(wf);
        await persistProjects();
      } else {
        const cur = Array.isArray(state.studioSettings?.workflows) ? state.studioSettings.workflows : [];
        state.studioSettings = await rpc('updateStudioSettings', { ...state.studioSettings, workflows: [...cur, wf] });
      }
      $('wf-slash').value = '';
      $('wf-title').value = '';
      $('wf-prompt').value = '';
      renderWorkflowsModalList();
      renderSlashMenu();
      showToast(`Saved /${slash}`);
    };
    $('workflows-list').onclick = async (e) => {
      const btn = e.target.closest('[data-del-wf]');
      if (!btn) return;
      const id = btn.dataset.delWf;
      const scope = btn.dataset.wfScope;
      if (scope === 'project') {
        const proj = activeProjectForChat();
        if (proj && Array.isArray(proj.workflows)) {
          proj.workflows = proj.workflows.filter((w) => w.id !== id);
          await persistProjects();
        }
      } else {
        const cur = Array.isArray(state.studioSettings?.workflows) ? state.studioSettings.workflows : [];
        state.studioSettings = await rpc('updateStudioSettings', { ...state.studioSettings, workflows: cur.filter((w) => w.id !== id) });
      }
      renderWorkflowsModalList();
      renderSlashMenu();
      showToast('Workflow removed');
    };

    $('btn-topbar-presets').onclick = openPresetsModal;
    $('btn-close-presets').onclick = () => $('presets-modal').classList.add('hidden');
    if ($('btn-open-settings')) $('btn-open-settings').onclick = () => openSettingsModal('general');
    if ($('btn-topbar-settings')) $('btn-topbar-settings').onclick = () => openSettingsModal('general');
    if ($('btn-close-settings')) $('btn-close-settings').onclick = () => $('settings-modal').classList.add('hidden');
    if ($('btn-settings-done')) $('btn-settings-done').onclick = () => $('settings-modal').classList.add('hidden');

    document.querySelectorAll('.settings-nav-btn[data-settings-tab]').forEach((btn) => {
      btn.onclick = () => switchSettingsTab(btn.dataset.settingsTab);
    });

    const setProgressMode = async (mode) => {
      state.studioSettings = await rpc('updateStudioSettings', {
        ...state.studioSettings,
        progressDisplayMode: mode
      });
      renderSettingsGeneral();
      renderEngineStatus();
      showToast(mode === 'animation' ? 'Waiting indicator: Strata Animation' : 'Waiting indicator: Elapsed Time');
    };
    if ($('s-progress-percent')) $('s-progress-percent').onclick = () => setProgressMode('animation');
    if ($('s-progress-time')) $('s-progress-time').onclick = () => setProgressMode('time');

    const setLoopsMode = (tidy) => {
      if (state.loopsDefaultCollapsed === tidy) return;
      $('btn-toggle-loops')?.click();
    };
    if ($('s-loops-open')) $('s-loops-open').onclick = () => setLoopsMode(false);
    if ($('s-loops-tidy')) $('s-loops-tidy').onclick = () => setLoopsMode(true);

    ['s-chk-tools-enabled', 's-chk-auto-approve', 's-chk-auto-compact', 's-chk-verify-builds', 's-chk-keep-samplers', 's-num-compact-pct'].forEach((id) => {
      if ($(id)) $(id).onchange = () => saveStudioSettingsFromUi('settings');
    });
    if ($('s-num-max-rounds')) {
      $('s-num-max-rounds').oninput = () => {
        const raw = parseInt($('s-num-max-rounds').value, 10);
        const val = Number.isFinite(raw) && raw >= 0 ? raw : 50;
        if ($('s-max-rounds-badge')) $('s-max-rounds-badge').textContent = val === 0 ? '∞ Unlimited' : `${val} rounds`;
        document.querySelectorAll('[data-s-max-rounds]').forEach((c) => {
          c.classList.toggle('active', Number(c.dataset.sMaxRounds) === val);
        });
      };
      $('s-num-max-rounds').onchange = async () => {
        await saveStudioSettingsFromUi('settings');
        const v = Number(state.studioSettings?.maxAgentRounds ?? 50);
        showToast(v === 0 ? 'Max agent rounds set to Unlimited' : `Max agent rounds set to ${v}`);
      };
    }
    document.querySelectorAll('[data-s-max-rounds]').forEach((chip) => {
      chip.onclick = async () => {
        if ($('s-num-max-rounds')) $('s-num-max-rounds').value = chip.dataset.sMaxRounds;
        await saveStudioSettingsFromUi('settings');
        const v = Number(state.studioSettings?.maxAgentRounds ?? 50);
        showToast(v === 0 ? 'Max agent rounds set to Unlimited' : `Max agent rounds set to ${v}`);
      };
    });

    const handleEjectModel = async () => {
      try {
        const res = await rpc('ejectModel');
        state.engineStatus = res.engineStatus || { state: 'stopped' };
        syncEngineLoadTicker();
        renderEngineStatus();
        renderSettingsModelsList();
        showToast('Model ejected — VRAM & System RAM freed');
      } catch (err) {
        showToast(`Eject failed: ${err.message}`);
      }
    };
    if ($('btn-settings-eject-model')) $('btn-settings-eject-model').onclick = handleEjectModel;
    if ($('btn-settings-open-models-dir')) $('btn-settings-open-models-dir').onclick = () => rpc('openModelsFolder');
    if ($('btn-settings-rescan-models')) {
      $('btn-settings-rescan-models').onclick = async () => {
        state.models = await rpc('scanModels');
        renderPresetsSidebar();
        renderSettingsModelsList();
        showToast(`Found ${state.models.length} local model(s)`);
      };
    }
    if ($('btn-settings-explore-models')) {
      $('btn-settings-explore-models').onclick = () => {
        $('settings-modal')?.classList.add('hidden');
        openExploreModal();
      };
    }
    if ($('settings-models-list')) {
      $('settings-models-list').onclick = async (e) => {
        const ejectBtn = e.target.closest('[data-eject-model]');
        if (ejectBtn) {
          await handleEjectModel();
          return;
        }
        const loadBtn = e.target.closest('[data-load-model]');
        if (loadBtn) {
          const val = loadBtn.dataset.loadModel;
          const p = activePreset() || state.presets[0];
          if (!p || !val) return;
          try {
            const updated = { ...p, modelPath: val, engineBackend: 'auto' };
            const saveRes = await rpc('savePreset', updated);
            state.presets = saveRes.presets || state.presets;
            state.activePresetId = saveRes.saved?.id || p.id;
            await rpc('applyPreset', { id: state.activePresetId, forceRestart: true });
            renderPresetsSidebar();
            renderSettingsModelsList();
            showToast(`Loading ${formatModelDisplayName(val)}…`);
          } catch (err) {
            showToast(`Load failed: ${err.message}`);
          }
          return;
        }
        const delBtn = e.target.closest('[data-delete-model]');
        if (delBtn) {
          const targetPath = delBtn.dataset.deleteModel;
          if (deleteModelConfirmPath.toLowerCase() !== targetPath.toLowerCase()) {
            deleteModelConfirmPath = targetPath;
            clearTimeout(deleteModelConfirmTimer);
            deleteModelConfirmTimer = setTimeout(() => {
              deleteModelConfirmPath = '';
              if (!$('settings-modal')?.classList.contains('hidden')) renderSettingsModelsList();
            }, 4000);
            renderSettingsModelsList();
            return;
          }
          deleteModelConfirmPath = '';
          clearTimeout(deleteModelConfirmTimer);
          try {
            const res = await rpc('deleteLocalModel', { modelPath: targetPath });
            state.models = res.models || [];
            state.presets = res.presets || state.presets;
            if (res.engineStatus) {
              state.engineStatus = res.engineStatus;
              syncEngineLoadTicker();
            }
            populateModelSelect(activePreset()?.modelPath || '');
            renderPresetsSidebar();
            renderSettingsModelsList();
            const freedGb = (Number(res.freedBytes || 0) / (1024 * 1024 * 1024)).toFixed(2);
            showToast(`Deleted model (${res.deletedFiles || 1} file(s), freed ${freedGb} GiB)`);
          } catch (err) {
            showToast(`Delete failed: ${err.message}`);
          }
        }
      };
    }

    if ($('btn-settings-open-presets')) {
      $('btn-settings-open-presets').onclick = () => {
        $('settings-modal')?.classList.add('hidden');
        openPresetsModal();
      };
    }
    if ($('btn-settings-apply-sampling')) {
      $('btn-settings-apply-sampling').onclick = async () => {
        const p = activePreset();
        if (!p) return;
        const updated = {
          ...p,
          temperature: Number($('s-temp').value) || 0,
          topP: Number($('s-topp').value) || 0.9,
          topK: parseInt($('s-topk').value, 10) || 20,
          minP: $('s-minp')?.value === '' ? 0.05 : Math.max(0, Math.min(1, Number($('s-minp').value) || 0)),
          repeatPenalty: Number($('s-rep').value) || 1.05,
          presencePenalty: $('s-pres').value === '' ? 1.3 : Math.max(0, Number($('s-pres').value) || 0),
          dryMultiplier: $('s-dry').value === '' ? 0.5 : Math.max(0, Number($('s-dry').value) || 0),
          maxTokens: parseInt($('s-maxtok').value, 10) || 8192,
          thinkingBudget: Math.max(0, parseInt($('s-thinkbudget').value, 10) || 0)
        };
        const saveRes = await rpc('savePreset', updated);
        state.presets = saveRes.presets || state.presets;
        await rpc('applyPreset', { id: updated.id, forceRestart: false });
        renderPresetsSidebar();
        syncSettingsSamplingFromPreset();
        showToast('Sampling settings applied instantly!');
      };
    }
    if ($('btn-settings-open-mcp')) {
      $('btn-settings-open-mcp').onclick = () => {
        $('settings-modal')?.classList.add('hidden');
        $('btn-open-mcp')?.click();
      };
    }
    if ($('btn-settings-open-workflows')) {
      $('btn-settings-open-workflows').onclick = () => {
        $('settings-modal')?.classList.add('hidden');
        $('composer-workflows-btn')?.click();
      };
    }
    if ($('btn-settings-open-logs')) {
      $('btn-settings-open-logs').onclick = () => {
        $('settings-modal')?.classList.add('hidden');
        $('btn-open-logs')?.click();
      };
    }
    if ($('btn-settings-clean-browsers')) {
      $('btn-settings-clean-browsers').onclick = () => $('btn-clean-browsers')?.click();
    }

    $('modal-presets-list').onclick = (e) => {
      const item = e.target.closest('[data-mpid]');
      if (!item) return;
      const p = state.presets.find((x) => x.id === item.dataset.mpid);
      if (p) loadPresetIntoForm(p);
    };

    document.querySelectorAll('#presets-modal input, #presets-modal select, #presets-modal textarea').forEach((el) => {
      el.addEventListener('input', updateRestartHint);
      el.addEventListener('change', updateRestartHint);
    });
    $('p-ctx').addEventListener('input', (e) => {
      syncPresetCtxLabel(e.target.value);
      updateRestartHint();
    });
    document.querySelectorAll('.chip-xs[data-ctx-snap]').forEach((btn) => {
      btn.onclick = () => {
        const val = parseInt(btn.dataset.ctxSnap, 10) || 65536;
        $('p-ctx').value = String(val);
        syncPresetCtxLabel(val);
        updateRestartHint();
      };
    });

    $('btn-preset-new').onclick = () => {
      const base = activePreset() || {};
      loadPresetIntoForm({ ...base, id: `preset-${Date.now()}`, name: 'New Custom Preset', description: '' });
    };

    $('btn-preset-dup').onclick = () => {
      const draft = readFormPreset();
      loadPresetIntoForm({ ...draft, id: `preset-${Date.now()}`, name: `${draft.name} Copy` });
    };

    $('btn-preset-del').onclick = async () => {
      try {
        const res = await rpc('deletePreset', { id: state.editingPresetId });
        state.presets = res.presets;
        state.activePresetId = res.activePresetId;
        renderPresetsSidebar();
        loadPresetIntoForm(activePreset());
        showToast('Preset deleted');
      } catch (err) {
        showToast(err.message);
      }
    };

    if ($('btn-open-explore')) $('btn-open-explore').onclick = openExploreModal;
    if ($('btn-presets-explore')) $('btn-presets-explore').onclick = openExploreModal;
    if ($('btn-close-explore')) $('btn-close-explore').onclick = () => $('explore-models-modal').classList.add('hidden');
    if ($('btn-explore-search')) {
      $('btn-explore-search').onclick = () => {
        clearTimeout(exploreSearchTimer);
        state.explore.selectedRepo = null;
        loadExploreModels($('explore-search-input').value.trim(), 'all');
      };
    }
    if ($('btn-explore-clear')) {
      $('btn-explore-clear').onclick = () => {
        $('explore-search-input').value = '';
        state.explore.selectedRepo = null;
        loadExploreModels('', 'popular');
      };
    }
    if ($('explore-sort')) {
      $('explore-sort').onchange = () => {
        const sort = $('explore-sort').value;
        if ((sort === 'best_pc' || sort === 'fastest') && state.explore.models.length > 0) {
          renderExploreModelsList();
          const visible = getVisibleExploreModels();
          if (visible.length && !visible.some((m) => m.repoId === state.explore.selectedRepo)) {
            selectExploreModel(visible[0].repoId);
          }
          return;
        }
        const q = $('explore-search-input')?.value.trim() || '';
        state.explore.selectedRepo = null;
        loadExploreModels(q, q ? 'all' : state.explore.category);
      };
    }
    if ($('btn-explore-fits-only')) {
      $('btn-explore-fits-only').onclick = () => {
        state.explore.fitsOnly = !state.explore.fitsOnly;
        $('btn-explore-fits-only').classList.toggle('active', state.explore.fitsOnly);
        renderExploreModelsList();
        const visible = getVisibleExploreModels();
        if (visible.length && !visible.some((m) => m.repoId === state.explore.selectedRepo)) {
          selectExploreModel(visible[0].repoId);
        }
      };
    }
    if ($('explore-search-input')) {
      $('explore-search-input').addEventListener('input', () => {
        const q = $('explore-search-input').value.trim();
        if ($('btn-explore-clear')) $('btn-explore-clear').classList.toggle('hidden', !q);
        clearTimeout(exploreSearchTimer);
        exploreSearchTimer = setTimeout(() => {
          state.explore.selectedRepo = null;
          loadExploreModels(q, q ? 'all' : 'popular');
        }, 420);
      });
      $('explore-search-input').addEventListener('keydown', (e) => {
        if (e.key === 'Enter') {
          e.preventDefault();
          clearTimeout(exploreSearchTimer);
          state.explore.selectedRepo = null;
          loadExploreModels($('explore-search-input').value.trim(), 'all');
        }
      });
    }
    if ($('explore-categories')) {
      $('explore-categories').onclick = (e) => {
        const chip = e.target.closest('[data-explore-cat]');
        if (!chip) return;
        clearTimeout(exploreSearchTimer);
        $('explore-search-input').value = '';
        state.explore.selectedRepo = null;
        loadExploreModels('', chip.dataset.exploreCat);
      };
    }
    if ($('explore-models-list')) {
      $('explore-models-list').onclick = (e) => {
        const card = e.target.closest('[data-explore-repo]');
        if (!card) return;
        selectExploreModel(card.dataset.exploreRepo);
      };
    }
    if ($('explore-quants-panel')) {
      $('explore-quants-panel').onclick = async (e) => {
        const hfBtn = e.target.closest('[data-open-hf]');
        if (hfBtn) {
          rpc('openExternalUrl', { url: `https://huggingface.co/${hfBtn.dataset.openHf}` }).catch((err) => showToast(err.message));
          return;
        }
        const useInstalledBtn = e.target.closest('[data-use-installed]');
        if (useInstalledBtn) {
          const qData = state.explore.quantsData;
          const matchQ = qData?.quants?.find((x) => x.installedPath === useInstalledBtn.dataset.useInstalled);
          activateDownloadedOrLocalModel(useInstalledBtn.dataset.useInstalled, qData?.repoId, matchQ?.quantLabel || 'GGUF');
          return;
        }
        const btn = e.target.closest('[data-download-quant]');
        if (!btn) {
          const quantRow = e.target.closest('[data-select-quant]');
          if (quantRow) {
            state.explore.selectedQuantIdx = Number(quantRow.dataset.selectQuant);
            renderExploreQuantsPanel();
          }
          return;
        }
        const qData = state.explore.quantsData;
        const quant = qData?.quants?.[Number(btn.dataset.downloadQuant)];
        if (!quant) return;
        const mmproj = $('chk-include-mmproj')?.checked ? qData.mmprojFile : null;
        try {
          btn.disabled = true;
          btn.textContent = 'Starting...';
          await rpc('downloadOnlineModel', {
            repoId: qData.repoId,
            quantLabel: quant.quantLabel,
            files: quant.files,
            mmprojFile: mmproj,
            engineBackend: qData.engineBackend
          });
          showToast(`Downloading ${qData.repoId} (${quant.quantLabel})...`);
        } catch (err) {
          showToast(`Download error: ${err.message}`);
        } finally {
          btn.disabled = false;
          btn.textContent = `Download`;
        }
      };
    }
    if ($('btn-install-llamacpp')) {
      $('btn-install-llamacpp').onclick = async () => {
        if (state.explore.installingLlama) return;
        state.explore.installingLlama = true;
        renderExploreCapabilities();
        $('llama-install-bar')?.classList.remove('hidden');
        try {
          await rpc('installLlamaCpp');
        } catch (err) {
          state.explore.installingLlama = false;
          renderExploreCapabilities();
          showToast(`llama.cpp install failed: ${err.message}`);
        }
      };
    }
    if ($('explore-downloads-bar')) {
      $('explore-downloads-bar').onclick = async (e) => {
        const cancelBtn = e.target.closest('[data-cancel-dl]');
        if (cancelBtn) {
          rpc('cancelModelDownload', { downloadId: cancelBtn.dataset.cancelDl }).catch(() => {});
          return;
        }
        const dismissBtn = e.target.closest('[data-dismiss-dl]');
        if (dismissBtn) {
          state.explore.downloads.delete(dismissBtn.dataset.dismissDl);
          renderExploreDownloadsBar();
          return;
        }
        const useBtn = e.target.closest('[data-use-downloaded]');
        if (useBtn) {
          state.models = await rpc('scanModels');
          renderPresetsSidebar();
          activateDownloadedOrLocalModel(useBtn.dataset.useDownloaded, useBtn.dataset.useRepo, useBtn.dataset.useQuant);
        }
      };
    }

    // Smooth global Escape + backdrop click-outside dismissal for modals/drawers
    document.querySelectorAll('.modal-backdrop').forEach((bd) => {
      bd.addEventListener('mousedown', (e) => {
        if (e.target === bd) bd.classList.add('hidden');
      });
    });
    document.addEventListener('keydown', (e) => {
      if (e.key !== 'Escape') return;
      const overlayIds = ['settings-modal', 'explore-models-modal', 'presets-modal', 'project-modal', 'workflows-modal', 'save-code-modal', 'mcp-drawer', 'logs-drawer'];
      for (const id of overlayIds) {
        const el = $(id);
        if (el && !el.classList.contains('hidden')) {
          el.classList.add('hidden');
          e.preventDefault();
          break;
        }
      }
    });

    $('btn-scan-models').onclick = async () => {
      state.models = await rpc('scanModels');
      populateModelSelect($('p-model').value);
      renderPresetsSidebar();
      showToast(`Found ${state.models.length} local model(s)`);
    };

    $('btn-preset-save').onclick = async () => {
      const draft = readFormPreset();
      const res = await rpc('savePreset', draft);
      state.presets = res.presets;
      state.editingPresetId = res.saved.id;
      renderPresetsSidebar();
      renderModalPresetList();
      showToast('Preset saved');
    };

    $('btn-preset-save-apply').onclick = async () => {
      const draft = readFormPreset();
      const saveRes = await rpc('savePreset', draft);
      state.presets = saveRes.presets;
      const applyRes = await rpc('applyPreset', { id: saveRes.saved.id, forceRestart: saveRes.needsRestart });
      state.activePresetId = applyRes.activePresetId;
      renderPresetsSidebar();
      $('presets-modal').classList.add('hidden');
      showToast(applyRes.restarted ? 'Preset applied — restarting engine...' : 'Preset saved & applied instantly!');
    };

    $('btn-preset-optimize').onclick = async () => {
      if (state.optimizing) return;
      const modelPath = $('p-model').value;
      if (!modelPath) { showToast('Select a model first.'); return; }
      const ctx = parseInt($('p-ctx').value, 10) || 65536;
      const kv = $('p-kv').value || 'q8';
      const mode = $('p-optimize-mode')?.value || 'logic';
      state.optimizing = true;
      $('btn-preset-optimize').disabled = true;
      $('btn-preset-optimize').textContent = 'Starting...';
      $('optimize-panel').classList.remove('hidden');
      $('optimize-results').innerHTML = '';
      try {
        await rpc('optimizeModel', { modelPath, ctx, kv, mode });
      } catch (err) {
        state.optimizing = false;
        $('btn-preset-optimize').disabled = false;
        $('btn-preset-optimize').textContent = '⚡ Auto-Optimize';
        showToast(`Optimizer error: ${err.message}`);
      }
    };
    $('btn-optimize-cancel').onclick = () => {
      rpc('cancelOptimize').catch(() => {});
    };

    // Projects
    $('btn-new-project').onclick = () => {
      $('proj-name').value = '';
      $('proj-folder').value = '';
      $('proj-instructions').value = '';
      $('project-modal').classList.remove('hidden');
    };
    $('btn-close-project').onclick = () => $('project-modal').classList.add('hidden');
    $('btn-proj-cancel').onclick = () => $('project-modal').classList.add('hidden');

    $('btn-proj-browse').onclick = async () => {
      const folder = await rpc('pickFolder');
      if (folder) {
        $('proj-folder').value = folder;
        if (!$('proj-name').value.trim()) {
          $('proj-name').value = folder.split(/[\\/]/).pop() || 'Project';
        }
      }
    };

    $('btn-proj-save').onclick = async () => {
      const name = $('proj-name').value.trim();
      const folderPath = $('proj-folder').value.trim();
      if (!name || !folderPath) {
        showToast('Enter a project name and choose a folder.');
        return;
      }
      const proj = {
        id: `proj-${Date.now()}`,
        name,
        folderPath,
        instructions: $('proj-instructions').value,
        createdAt: Date.now()
      };
      state.projects.push(proj);
      state.filterProjectId = proj.id;
      const curChat = activeChat();
      if (curChat && (curChat.messages || []).length === 0 && !curChat.projectId) {
        curChat.projectId = proj.id;
        await persistChats(curChat, true);
      }
      await persistProjects();
      $('project-modal').classList.add('hidden');
      renderProjects();
      renderChats();
      await refreshStrataRules();
      showToast(`Project '${name}' linked to folder & Filesystem MCP`);
    };

    $('projects-list').onclick = async (e) => {
      const del = e.target.closest('[data-del-proj]');
      if (del) {
        const pid = del.dataset.delProj;
        state.projects = state.projects.filter((p) => p.id !== pid);
        if (state.filterProjectId === pid) state.filterProjectId = null;
        await persistProjects();
        renderProjects();
        renderChats();
        return;
      }
      const item = e.target.closest('[data-proj]');
      if (!item) return;
      const pid = item.dataset.proj;
      state.filterProjectId = state.filterProjectId === pid ? null : pid;
      renderProjects();
      renderChats();
      refreshStrataRules();
      refreshSidebarWorkspaceFiles();
    };

    $('btn-clear-project-filter').onclick = () => {
      state.filterProjectId = null;
      renderProjects();
      renderChats();
      refreshSidebarWorkspaceFiles();
    };

    $('btn-refresh-files').onclick = () => {
      const p = state.projects.find((x) => x.id === state.filterProjectId);
      if (p) refreshProjectFiles(p.folderPath);
    };

    $('btn-open-folder').onclick = () => {
      const p = state.projects.find((x) => x.id === state.filterProjectId);
      if (p) rpc('openInExplorer', { folderPath: p.folderPath });
    };

    $('project-files-list').onclick = async (e) => {
      const attachBtn = e.target.closest('[data-attach-file]');
      if (attachBtn) {
        e.stopPropagation();
        try {
          const att = await rpc('readProjectFile', { fullPath: attachBtn.dataset.attachFile });
          state.attachments.push(att);
          renderAttachments();
          showToast(`Attached ${att.name}`);
        } catch (err) {
          showToast(err.message);
        }
        return;
      }
      const row = e.target.closest('[data-fullpath]');
      if (!row) return;
      openFilePreview(row.dataset.fullpath);
    };

    // Chats list
    $('chat-search').oninput = renderChats;
    $('chats-list').onclick = async (e) => {
      const del = e.target.closest('[data-del-chat]');
      if (del) {
        const cid = del.dataset.delChat;
        state.chats = state.chats.filter((c) => c.id !== cid);
        if (state.activeChatId === cid) state.activeChatId = state.chats[0]?.id || null;
        rpc('deleteChat', { id: cid }).catch(() => {});
        closeFilePreview();
        hydrateTouchedFilesFromChat(activeChat());
        refreshSidebarWorkspaceFiles();
        renderChats();
        renderMessages();
        renderProjects();
        return;
      }
      const item = e.target.closest('[data-chat]');
      if (!item) return;
      state.activeChatId = item.dataset.chat;
      state.autoFollow = true;
      closeFilePreview();
      hydrateTouchedFilesFromChat(activeChat());
      refreshSidebarWorkspaceFiles();
      renderChats();
      renderMessages();
      refreshStrataRules();
    };

    // Message actions, loop toggles, tool approvals, continue, & code copy / save
    $('messages-list').onclick = async (e) => {
      const loopBtn = e.target.closest('[data-toggle-loop]');
      if (loopBtn) {
        const capsule = loopBtn.closest('.loop-capsule');
        const turnEl = loopBtn.closest('.assistant-turn');
        const key = loopBtn.dataset.toggleLoop;
        const cur = capsule ? capsule.classList.contains('open') : !state.loopsDefaultCollapsed;
        state.turnLoopOpen.set(key, !cur);
        const chat = activeChat();
        if (turnEl && chat) {
          const midx = Number(turnEl.dataset.midx);
          const m = chat.messages[midx];
          if (m) syncAssistantTurnDom(turnEl, m, midx, state.isStreaming && m === state.activeAssistantMsg);
        }
        return;
      }

      const stepBtn = e.target.closest('[data-toggle-step]');
      if (stepBtn) {
        const stepRow = stepBtn.closest('.step-row');
        const turnEl = stepBtn.closest('.assistant-turn');
        const key = stepBtn.dataset.toggleStep;
        const cur = stepRow ? stepRow.classList.contains('open') : (state.stepOpen.get(key) ?? false);
        state.stepOpen.set(key, !cur);
        const chat = activeChat();
        if (turnEl && chat) {
          const midx = Number(turnEl.dataset.midx);
          const m = chat.messages[midx];
          if (m) syncAssistantTurnDom(turnEl, m, midx, state.isStreaming && m === state.activeAssistantMsg);
        }
        return;
      }

      const compactBtn = e.target.closest('[data-toggle-compact]');
      if (compactBtn) {
        const card = compactBtn.closest('.compact-card');
        const key = compactBtn.dataset.toggleCompact;
        const cur = card ? card.classList.contains('open') : Boolean(state.compactCardOpen.get(key));
        const next = !cur;
        state.compactCardOpen.set(key, next);
        if (card) card.classList.toggle('open', next);
        return;
      }

      const approveBtn = e.target.closest('.tc-approve');
      if (approveBtn) {
        const r = state.approvalResolvers.get(approveBtn.dataset.tcid);
        if (r) { state.approvalResolvers.delete(approveBtn.dataset.tcid); r(true); }
        return;
      }
      const denyBtn = e.target.closest('.tc-deny');
      if (denyBtn) {
        const r = state.approvalResolvers.get(denyBtn.dataset.tcid);
        if (r) { state.approvalResolvers.delete(denyBtn.dataset.tcid); r(false); }
        return;
      }

      const copyBtn = e.target.closest('.cb-copy');
      if (copyBtn) {
        const b = codeBlockStore.get(copyBtn.dataset.cb);
        if (b) {
          await navigator.clipboard.writeText(b.code);
          copyBtn.textContent = 'Copied';
          setTimeout(() => { copyBtn.textContent = 'Copy'; }, 1500);
          showToast('Code copied');
        }
        return;
      }

      const saveBtn = e.target.closest('.cb-save');
      if (saveBtn) {
        const b = codeBlockStore.get(saveBtn.dataset.cb);
        if (!b) return;
        const proj = activeProjectForChat();
        const ext = guessExt(b.lang);
        const suggested = `generated.${ext}`;
        if (proj) {
          state.pendingSaveCode = { project: proj, code: b.code };
          $('save-code-filename').value = suggested;
          $('save-code-target-dir').textContent = `Target: ${proj.folderPath}`;
          $('save-code-modal').classList.remove('hidden');
        } else {
          const res = await rpc('saveFileAs', { suggestedName: suggested, content: b.code });
          if (res?.path) showToast(`Saved to ${res.path}`);
        }
        return;
      }

      const msgCopy = e.target.closest('.msg-copy');
      if (msgCopy) {
        const chat = activeChat();
        const m = chat?.messages[Number(msgCopy.dataset.midx)];
        if (m) {
          const texts = Array.isArray(m.steps) ? m.steps.filter((s) => s.type === 'text').map((s) => s.text) : [];
          if (m.content) texts.push(m.content);
          await navigator.clipboard.writeText(texts.join('\n\n'));
          showToast('Reply copied');
        }
        return;
      }

      const msgCont = e.target.closest('.msg-continue');
      if (msgCont && !state.isStreaming) {
        const chat = activeChat();
        const m = chat?.messages[Number(msgCont.dataset.midx)];
        if (chat && m) {
          await refreshStrataRules();
          await runAgentLoop(chat, activePreset(), activeProjectForChat(), m);
        }
        return;
      }

      const msgRegen = e.target.closest('.msg-regen');
      if (msgRegen && !state.isStreaming) {
        const chat = activeChat();
        const idx = Number(msgRegen.dataset.midx);
        if (!chat || idx < 1) return;
        chat.messages = chat.messages.slice(0, idx);
        renderMessages();
        await refreshStrataRules();
        await runAgentLoop(chat, activePreset(), activeProjectForChat());
      }
    };

    $('btn-close-save-code').onclick = () => $('save-code-modal').classList.add('hidden');
    $('btn-save-code-confirm').onclick = async () => {
      if (!state.pendingSaveCode) return;
      const filename = $('save-code-filename').value.trim();
      if (!filename) return;
      try {
        await rpc('saveFileToProject', {
          folderPath: state.pendingSaveCode.project.folderPath,
          filename,
          content: state.pendingSaveCode.code
        });
        $('save-code-modal').classList.add('hidden');
        showToast(`Saved ${filename}`);
        if (state.filterProjectId === state.pendingSaveCode.project.id) {
          refreshProjectFiles(state.pendingSaveCode.project.folderPath);
        }
      } catch (err) {
        showToast(err.message);
      }
    };
    $('btn-save-code-as').onclick = async () => {
      if (!state.pendingSaveCode) return;
      const res = await rpc('saveFileAs', {
        suggestedName: $('save-code-filename').value.trim() || 'snippet.txt',
        content: state.pendingSaveCode.code
      });
      if (res?.path) {
        $('save-code-modal').classList.add('hidden');
        showToast(`Saved to ${res.path}`);
      }
    };

    // Quick chips
    document.querySelectorAll('.chip').forEach((chip) => {
      chip.onclick = () => sendMessage(chip.dataset.prompt);
    });

    // Composer & attachments
    const stopAllActiveWork = () => {
      state.abortController?.abort();
      for (const [, r] of state.approvalResolvers) r(false);
      state.approvalResolvers.clear();
      for (const t of state.activityTasks) {
        if (t.status === 'running' && t.canCancel) {
          rpc('cancelTask', { taskId: t.id }).catch(() => {});
        }
      }
      showToast('Stopping active task...');
    };
    window.__stopAllActiveWork = stopAllActiveWork;
    $('btn-send').onclick = () => sendMessage();
    $('btn-stop-gen').onclick = stopAllActiveWork;

    const ta = $('prompt-input');
    let promptResizeRaf = 0;
    ta.addEventListener('input', () => {
      if (!promptResizeRaf) {
        promptResizeRaf = requestAnimationFrame(() => {
          promptResizeRaf = 0;
          ta.style.height = 'auto';
          ta.style.height = `${Math.min(180, ta.scrollHeight)}px`;
        });
      }
      renderSlashMenu();
    });
    ta.addEventListener('keydown', (e) => {
      const menu = $('slash-menu');
      const menuOpen = menu && !menu.classList.contains('hidden') && state.slashMatches.length > 0;
      if (menuOpen) {
        if (e.key === 'ArrowDown') {
          e.preventDefault();
          state.slashActiveIdx = (state.slashActiveIdx + 1) % state.slashMatches.length;
          renderSlashMenu();
          return;
        }
        if (e.key === 'ArrowUp') {
          e.preventDefault();
          state.slashActiveIdx = (state.slashActiveIdx - 1 + state.slashMatches.length) % state.slashMatches.length;
          renderSlashMenu();
          return;
        }
        if (e.key === 'Escape') {
          e.preventDefault();
          menu.classList.add('hidden');
          return;
        }
        if (e.key === 'Tab' || (e.key === 'Enter' && !e.shiftKey)) {
          const picked = state.slashMatches[state.slashActiveIdx];
          if (picked) {
            e.preventDefault();
            ta.value = `/${picked.slash} `;
            menu.classList.add('hidden');
            ta.focus();
            if (e.key === 'Enter' && !e.shiftKey) {
              // Allow user to add args or press Enter again to run
            }
            return;
          }
        }
      }
      if (e.key === 'Enter' && !e.shiftKey) {
        e.preventDefault();
        sendMessage();
      }
    });
    $('slash-menu').onclick = (e) => {
      const btn = e.target.closest('[data-slash-pick]');
      if (!btn) return;
      ta.value = `/${btn.dataset.slashPick} `;
      $('slash-menu').classList.add('hidden');
      ta.focus();
    };

    $('btn-attach').onclick = async () => {
      const att = await rpc('pickFileToAttach');
      if (att) { state.attachments.push(att); renderAttachments(); }
    };

    $('attachments-bar').onclick = (e) => {
      const rm = e.target.closest('[data-rm-att]');
      if (!rm) return;
      state.attachments.splice(Number(rm.dataset.rmAtt), 1);
      renderAttachments();
    };

    // Drag & drop image
    const comp = $('composer-box');
    comp.addEventListener('dragover', (e) => { e.preventDefault(); comp.classList.add('drag-over'); });
    comp.addEventListener('dragleave', () => comp.classList.remove('drag-over'));
    comp.addEventListener('drop', (e) => {
      e.preventDefault();
      comp.classList.remove('drag-over');
      const file = e.dataTransfer?.files?.[0];
      if (!file || !file.type.startsWith('image/')) return;
      const reader = new FileReader();
      reader.onload = () => {
        state.attachments.push({ name: file.name, isImage: true, content: reader.result });
        renderAttachments();
      };
      reader.readAsDataURL(file);
    });

    // Engine controls & Logs
    $('btn-engine-restart').onclick = () => rpc('restartEngine');
    $('btn-engine-stop').onclick = () => rpc('stopEngine');
    $('btn-open-logs').onclick = () => {
      $('logs-content').textContent = state.logs.join('\n');
      $('logs-drawer').classList.remove('hidden');
      $('logs-content').scrollTop = $('logs-content').scrollHeight;
    };
    $('btn-close-logs').onclick = () => $('logs-drawer').classList.add('hidden');
    $('btn-copy-logs').onclick = async () => {
      await navigator.clipboard.writeText(state.logs.join('\n'));
      showToast('Logs copied');
    };

    // Toggleable Right Preview, Files & Background Tasks Sidebar
    if ($('btn-toggle-preview')) $('btn-toggle-preview').onclick = () => toggleRightSidebarTab('preview');
    $('btn-toggle-activity').onclick = () => toggleRightSidebarTab('tasks');
    $('btn-toggle-files').onclick = () => toggleRightSidebarTab('files');
    if ($('btn-tab-preview')) $('btn-tab-preview').onclick = () => openRightSidebarTab('preview');
    $('btn-tab-files').onclick = () => openRightSidebarTab('files');
    $('btn-tab-tasks').onclick = () => openRightSidebarTab('tasks');
    if ($('btn-activity-wide')) {
      $('btn-activity-wide').onclick = () => {
        state.activityWide = !state.activityWide;
        localStorage.setItem('strata_activity_wide', String(state.activityWide));
        applyActivitySidebarOpen();
      };
    }
    $('btn-files-refresh').onclick = () => refreshSidebarWorkspaceFiles();
    $('btn-open-workspace-folder').onclick = () => {
      const root = activeWorkspaceRoot();
      if (root) rpc('openInExplorer', { folderPath: root });
    };
    $('files-filter-input').oninput = renderWorkspaceFilesList;
    $('btn-close-activity').onclick = () => {
      state.activityOpen = false;
      applyActivitySidebarOpen();
    };
    const handlePreviewUrlGo = () => {
      const val = $('preview-url-input')?.value.trim() || '';
      if (!val) return;
      if (/^(https?:\/\/|localhost|127\.0\.0\.1)/i.test(val)) {
        openUrlPreview(val);
      } else {
        const root = activeWorkspaceRoot();
        const match = (state.workspaceFiles || []).find((f) =>
          f.relativePath.toLowerCase() === val.toLowerCase() || f.fullPath.toLowerCase() === val.toLowerCase()
        );
        if (match) openFilePreview(match.fullPath);
        else if (root) openFilePreview(`${root.replace(/[\\/]+$/, '')}\\${val.replace(/^[\\/]+/, '')}`);
      }
    };
    if ($('btn-preview-go')) $('btn-preview-go').onclick = handlePreviewUrlGo;
    if ($('preview-url-input')) {
      $('preview-url-input').addEventListener('keydown', (e) => {
        if (e.key === 'Enter') {
          e.preventDefault();
          handlePreviewUrlGo();
        }
      });
    }
    if ($('btn-preview-reload')) {
      $('btn-preview-reload').onclick = async () => {
        await rpc('clearPreviewCache').catch(() => {});
        if (state.previewState.kind === 'url' && state.previewState.url) {
          const frame = $('live-preview-frame');
          if (frame) {
            try {
              const u = new URL(state.previewState.url);
              u.searchParams.set('_cb', String(Date.now()));
              frame.src = u.toString();
            } catch {
              frame.src = state.previewState.url;
            }
          }
        } else if (state.previewState.fullPath) {
          openFilePreview(state.previewState.fullPath);
        }
      };
    }
    if ($('btn-preview-external')) {
      $('btn-preview-external').onclick = async () => {
        try {
          if (state.previewState.kind === 'url' && state.previewState.url) {
            await rpc('openExternalUrl', { url: state.previewState.url });
          } else if (state.previewState.fullPath) {
            await rpc('openFileInEditor', { fullPath: state.previewState.fullPath });
          }
        } catch (err) {
          showToast(err.message);
        }
      };
    }
    if ($('btn-preview-mode')) {
      $('btn-preview-mode').onclick = () => {
        if (state.previewState.kind === 'empty' || state.previewState.kind === 'url') return;
        state.previewState.mode = state.previewState.mode === 'live' ? 'source' : 'live';
        renderPreviewStage();
      };
    }
    if ($('btn-preview-attach')) {
      $('btn-preview-attach').onclick = () => {
        if (!state.previewState.fullPath || state.previewState.isBinary) return;
        state.attachments.push({
          name: state.previewState.name || splitPathParts(state.previewState.fullPath).name,
          isImage: false,
          content: state.previewState.content || ''
        });
        renderAttachments();
        showToast(`Attached ${state.previewState.name}`);
      };
    }
    if ($('preview-targets-strip')) {
      $('preview-targets-strip').onclick = (e) => {
        const clearBtn = e.target.closest('[data-clear-preview-tabs]');
        if (clearBtn) {
          for (const t of collectPreviewTargets()) {
            state.dismissedPreviewTargets.add(t.key);
          }
          saveDismissedPreviewTargets();
          closeFilePreview();
          return;
        }
        const closeBtn = e.target.closest('[data-dismiss-preview-key]');
        if (closeBtn) {
          e.stopPropagation();
          const key = closeBtn.dataset.dismissPreviewKey;
          state.dismissedPreviewTargets.add(key);
          saveDismissedPreviewTargets();
          const curKey = state.previewState.kind === 'url'
            ? `url:${normalizePreviewUrl(state.previewState.url).toLowerCase()}`
            : (state.previewState.fullPath ? `file:${state.previewState.fullPath.toLowerCase()}` : '');
          if (curKey && curKey === key) {
            const remaining = collectPreviewTargets();
            if (remaining.length) {
              const next = remaining[0];
              if (next.type === 'url') openUrlPreview(next.target);
              else openFilePreview(next.target, true);
            } else {
              closeFilePreview();
            }
          } else {
            renderPreviewTargetsStrip();
          }
          return;
        }
        const chip = e.target.closest('[data-preview-target]');
        if (!chip) return;
        if (chip.dataset.previewTargetType === 'url') {
          openUrlPreview(chip.dataset.previewTarget);
        } else {
          openFilePreview(chip.dataset.previewTarget);
        }
      };
    }
    if ($('btn-preview-copy')) {
      $('btn-preview-copy').onclick = async () => {
        if (!state.previewState.content) return;
        try {
          await navigator.clipboard.writeText(state.previewState.content);
          showToast('File copied');
        } catch (err) {
          showToast(`Copy failed: ${err.message}`);
        }
      };
    }
    if ($('btn-preview-open')) {
      $('btn-preview-open').onclick = async () => {
        if (!state.previewState.fullPath) return;
        try {
          await rpc('openFileInEditor', { fullPath: state.previewState.fullPath });
        } catch (err) {
          showToast(err.message);
        }
      };
    }
    if ($('btn-preview-reveal')) {
      $('btn-preview-reveal').onclick = () => {
        if (!state.previewState.fullPath) return;
        rpc('openInExplorer', { selectFile: state.previewState.fullPath });
      };
    }
    $('btn-activity-clear').onclick = () => {
      state.activityTasks = state.activityTasks.filter((t) => t.status === 'running');
      renderActivitySidebar();
      showToast('Cleared completed background tasks');
    };
    $('btn-activity-stop-agent').onclick = () => window.__stopAllActiveWork?.();
    $('activity-tasks-list').onclick = async (e) => {
      const sendChatBtn = e.target.closest('[data-send-task-chat]');
      if (sendChatBtn) {
        const task = state.activityTasks.find((t) => t.id === sendChatBtn.dataset.sendTaskChat);
        if (task) {
          const taEl = $('prompt-input');
          const snippet = (task.output || '').slice(-3500);
          taEl.value = `Shell task (${task.status}, exit ${task.exitCode ?? 'n/a'}):\nCommand: ${task.title}\n\`\`\`\n${snippet}\n\`\`\`\nInspect this output and help fix/explain it.`;
          taEl.style.height = 'auto';
          taEl.style.height = `${Math.min(180, taEl.scrollHeight)}px`;
          taEl.focus();
          showToast('Inserted task output into composer');
        }
        return;
      }
      const killBtn = e.target.closest('[data-kill-task]');
      if (killBtn) {
        const tid = killBtn.dataset.killTask;
        killBtn.disabled = true;
        try {
          await rpc('cancelTask', { taskId: tid });
          showToast('Stopped background process');
        } catch (err) {
          showToast(err.message);
        }
        return;
      }
      const toggleBtn = e.target.closest('[data-toggle-task]');
      if (toggleBtn) {
        const card = toggleBtn.closest('.task-card');
        const tid = toggleBtn.dataset.toggleTask;
        const cur = card ? card.classList.contains('open') : Boolean(state.activityTaskOpen.get(tid));
        const next = !cur;
        state.activityTaskOpen.set(tid, next);
        if (card) card.classList.toggle('open', next);
      }
    };
    const handleSidebarFileClick = (e) => {
      const revealBtn = e.target.closest('[data-reveal-file]');
      if (revealBtn) {
        e.stopPropagation();
        rpc('openInExplorer', { selectFile: revealBtn.dataset.revealFile });
        return;
      }
      const row = e.target.closest('[data-preview-file]');
      if (!row) return;
      const fp = row.dataset.previewFile;
      if (row.dataset.fileOp === 'create_directory') {
        rpc('openInExplorer', { folderPath: fp });
        return;
      }
      openFilePreview(fp);
    };
    $('activity-files-list').onclick = handleSidebarFileClick;
    $('files-workspace-list').onclick = handleSidebarFileClick;

    const runQuickShellFromBar = async () => {
      const inp = $('quick-shell-input');
      const cmd = inp.value.trim();
      if (!cmd) return;
      inp.value = '';
      if (!state.activityOpen || state.activityTab !== 'tasks') {
        state.activityOpen = true;
        state.activityTab = 'tasks';
        applyActivitySidebarOpen();
      }
      const proj = activeProjectForChat();
      const cwd = proj?.folderPath || state.defaultWorkspaceDir || '';
      try {
        await rpc('runQuickShell', { command: cmd, cwd });
      } catch (err) {
        showToast(err.message);
      }
    };
    $('btn-quick-shell-run').onclick = runQuickShellFromBar;
    $('quick-shell-input').addEventListener('keydown', (e) => {
      if (e.key === 'Enter') {
        e.preventDefault();
        runQuickShellFromBar();
      }
    });
  }

  async function init() {
    setSplashStatus('Initializing workspace…');
    bindEvents();
    setSplashStatus('Loading workspace & conversations…');
    const data = await rpc('getInitialState');
    state.presets = data.presets || [];
    state.activePresetId = data.activePresetId || state.presets[0]?.id || '';
    state.studioSettings = data.studioSettings || state.studioSettings;
    state.projects = data.projects || [];
    state.chats = data.chats || [];
    for (const c of state.chats) {
      finalizeStaleRunningSteps(c);
      if (c.lastTotalTokens > 0 && c._charsAtLastUsage == null) {
        c._charsAtLastUsage = computeActiveChars(c);
      }
    }
    state.models = data.models || [];
    state.modelsDir = data.modelsDir || '';
    state.mcpServers = data.mcpServers || [];
    state.skills = data.skills || [];
    state.skillsDir = data.skillsDir || '';
    state.defaultWorkspaceDir = data.defaultWorkspaceDir || '';
    state.mcpConfigPath = data.mcpConfigPath || '';
    state.engineStatus = data.engineStatus || { state: 'starting' };
    syncEngineLoadTicker();
    state.logs = data.logs || [];
    state.apiBaseUrl = data.apiBaseUrl || 'http://127.0.0.1:8080';

    if (state.chats.length) {
      state.activeChatId = state.chats[0].id;
    }

    setSplashStatus('Preparing local AI engine…');
    renderPresetsSidebar();
    renderLoopModeButton();
    hydrateTouchedFilesFromChat(activeChat());
    applyActivitySidebarOpen();
    renderActivitySidebar();
    renderProjects();
    renderChats();
    renderMessages();
    renderMcpControls();
    refreshStrataRules();
    await refreshSidebarWorkspaceFiles();
    if (state.activityOpen && state.activityTab === 'preview' && state.previewState.kind === 'empty') {
      const targets = collectPreviewTargets();
      if (targets.length) {
        const first = targets[0];
        if (first.type === 'url') openUrlPreview(first.target);
        else openFilePreview(first.target, true);
      }
    }
    pollHardware();
    setInterval(pollHardware, 3000);
    dismissAppSplash();
  }

  init().catch((err) => {
    dismissAppSplash();
    showToast(`Init error: ${err.message}`);
  });
})();
