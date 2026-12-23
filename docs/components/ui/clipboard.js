// 剪贴板面板 <pane-clipboard>：搜索框、类型 / 标签筛选、已固定 / 今天 / 更早分组、条目、底部按键提示。照 WinUI 的 Views/ClipboardView。
//   <pane-clipboard id="clipboard" class="glass panel" data-open="true"></pane-clipboard>
//   clip.items = [{ id, type: "text|code|link|color|image|files", text, files, thumb, source, ago（分钟）, pinned, tags: ["工作"], rich（带格式）,
//                   device（别的电脑同步来的：那台电脑的名字；本机的不写）, original（别的电脑来的图片：remote / downloading / expired / notsynced / quota）, size（原图大小，如「1.2 MB」） }, …];
//   别的电脑复制的文件（剪贴板文件传输）：type: "files" 再带 items = [{ name, bytes, state: remote|queued|transferring|verifying|ready|failed|canceled|evicted,
//     route: lan|relay|none, done（已收到的字节）, error（不能获取的原因代码：lan_only / source_offline / relay_expired / quota_exceeded …）}]；files 写已收到的那几项。
//     每行右侧写大小 / 进度 / 对勾，下面一行写整组状态；行尾多一个「立即获取 / 取消获取 / 重试」，Enter 在一项都没收到时改为获取（演示里约 3 秒收完）
//   clip.devices = ["笔记本", …]   ← 同一账号的其他电脑（Pane 云，2026-11-24）。有的时候筛选条多一组「本机 + 各电脑」，搜索支持 @电脑名
//   clip.tags = [{ name: "工作", color: 1~6 或 null }, …]   ← 标签定义（顺序即筛选条上的顺序）；条目的 tags 只存名字
//   clip.sourceIcon = (来源名) => ({ icon: "chat", color: ["#3ddc84", "#13a85a"] }) 或 null   ← 来源程序的小图标（可选）
//   clip.features = { send: true, words: true, vault: false }   ← 对应的能力开着：「交给启动器」「分词」的按钮和底栏提示、「存入密钥库」菜单项才出现
//     vault 即 Agent 接口启用：条目的 sensitive = { on, kind, hint, parts（片段数）, manual: true|false|null } 识别为敏感时只显示种类和首尾几位（掩码），
//     操作列表多「标为敏感 / 取消敏感」，手动改过的再多「恢复自动识别」；停用时不显示掩码、不出这几项（识别结果保留，重新启用后照旧）
//   clip.hintsMode = "button" | "always" | "off"   ← 按键提示（2026-11-23）：默认收起为搜索框右边的键盘按钮，悬停浮出全部快捷键；always 是原来的底栏；off 不显示
//   clip.pinned = true | false   ← 钉住面板（2026-11-25）：搜索框右边的图钉 / Ctrl+Shift+P；钉住时粘贴后、点别处都不收起（收不收起由页面决定），reset() 取消钉住
// 事件（event.detail.item 是条目）：paste（detail.plain：Shift+Enter 粘贴为纯文本）、send（交给启动器）、words（分词）、json（JSON 工具）、
// pin（固定 / 取消固定之后）、delete（删除之后）、close（空输入时按 Esc）、
// dragged-out（把条目拖出面板并放下之后；收不收起由页面决定，同 paste）、
// copy（只复制、不粘贴：Ctrl+C 或操作列表「复制」；收不收起由页面决定，同 paste）、
// action（操作列表里执行了一项，detail.action：paste-path / paste-name / paste-file / paste-hex / paste-rgb / open / reveal / open-link / save-as …）、
// tags（条目的标签变了，detail.tags）、tag-created（新建了标签，detail.tag）、edit（保存了编辑，detail.text、detail.paste）、
// resize（拖动边缘改了高度，detail.height；null = 恢复默认）、pin-panel（钉住 / 取消钉住，detail.pinned）、moved（在搜索行空白处拖动挪了位置）。
// 方法：reset()（每次呼出：已固定区收起、顺序归位、退出操作列表 / 标签 / 编辑、取消钉住、焦点进搜索框）、handleKey(e)（页面把按键转过来时用，处理了返回 true）、refresh()（重新对位高亮）。
// 交互规则（设计说明「剪贴板」「剪贴板操作列表、标签、编辑、高度」）：Alt+1～9 只给时间线（Alt+1 永远是最新复制的）；已固定多于 3 条时收起，只露前 3 条和「还有 N 条」；
// 面板开着时顺序和所在区不动（取消固定的先留在原位），换搜索词、换筛选、重新呼出时归位。
// Ctrl+K / 右键：列表就地换成这一条的操作（同启动器，不弹菜单）；Ctrl+T：就地换成标签选择；Ctrl+E：文字条目原地展开成编辑框。
// Ctrl+C（issue 127）：选中条目只写回剪贴板、不粘贴；搜索框里有选中文字时仍是复制那段文字（不抢输入框）。
(() => {
  "use strict";
  const FILTERS = [["all", "Common_All"], ["text", "Common_Text"], ["image", "Common_Image"], ["files", "Common_File"], ["pinned", "Clipboard_Pinned"]];
  const TEXTY = new Set(["text", "code", "link", "color"]);
  const TYPE_ICON = { text: "text", code: "code", link: "link", color: "drop", image: "image", files: "folder" };
  const PIN_PEEK = 3;
  const MORE = { more: true };
  const TAG_SHOW = 2;                 // 条目说明行上最多露几个标签，其余写「+N」
  const MIN_H = 360, DEFAULT_H = 640; // 拖动高度：最矮放得下搜索、筛选和 4 条；双击恢复默认
  const STORE = "pane.proto.clipHeight";
  const MIN_W = 320;                  // 拖动宽度（issue 124）：最窄紧凑档 320，最宽视口的 90%；双击回到设置里选的档位
  const STORE_W = "pane.proto.clipWidth";

  const ago = (min) =>
    min < 1 ? Pane.t("Clipboard_JustNow")
    : min < 60 ? Pane.t("Clipboard_MinutesAgo", min)
    : min < 1440 ? Pane.t("Clipboard_HoursAgo", Math.floor(min / 60))
    : min < 2880 ? Pane.t("Clipboard_Yesterday")
    : Pane.t("Clipboard_DaysAgo", Math.floor(min / 1440));

  const mark = (text, q) => {
    const i = q ? text.toLowerCase().indexOf(q) : -1;
    if (i < 0) return Pane.esc(text);
    return Pane.esc(text.slice(0, i)) + "<mark>" + Pane.esc(text.slice(i, i + q.length)) + "</mark>" + Pane.esc(text.slice(i + q.length));
  };
  const baseName = (p) => p.split(/[\\/]/).pop();
  // 操作列表、标签选择的标题行：这一条的一句话摘要
  // 别的电脑来的文件：状态文字和能做什么（同 WinUI 的 ClipFileText）
  const FINAL = new Set(["lan_only", "relay_expired", "relay_disabled", "quota_exceeded", "subscription_required", "too_large", "source_changed", "denied", "files_disabled"]);
  const RUNNING = new Set(["queued", "transferring", "verifying"]);
  const startable = (f) => f.state !== "ready" && !RUNNING.has(f.state) && !(f.error && FINAL.has(f.error));
  const fileActive = (c) => !!c.items?.some((f) => RUNNING.has(f.state));
  const fileCanFetch = (c) => !!c.items?.some(startable);
  const fileRetry = (c) => !!c.items?.some((f) => startable(f) && (f.state === "failed" || f.state === "canceled"));
  const size = (b) => b >= 1073741824 ? `${(b / 1073741824).toFixed(1).replace(/\.0$/, "")} GB` : b >= 1048576 ? `${(b / 1048576).toFixed(1).replace(/\.0$/, "")} MB` : `${Math.max(1, b >> 10)} KB`;
  const pct = (done, total) => `${total > 0 ? Math.min(100, Math.floor(done * 100 / total)) : 100}%`;
  const ERRORS = { lan_only: "Clipboard_FileError_LanOnly", source_offline: "Clipboard_FileError_SourceOffline", relay_disabled: "Clipboard_FileError_RelayDisabled",
    relay_expired: "Clipboard_FileError_RelayExpired", relay_pending: "Clipboard_FileError_RelayPending", quota_exceeded: "Clipboard_FileError_Quota",
    subscription_required: "Clipboard_FileError_Subscription", too_large: "Clipboard_FileError_TooLarge", source_changed: "Clipboard_FileError_SourceChanged",
    disk_full: "Clipboard_FileError_DiskFull", verify_failed: "Clipboard_FileError_Verify", denied: "Clipboard_FileError_Denied", blocked: "Clipboard_FileError_Blocked",
    network: "Cloud_Error_Network", files_disabled: "Clipboard_FileError_Disabled" };
  const fileTail = (f) => ({ ready: "", transferring: pct(f.done ?? 0, f.bytes), verifying: Pane.t("Clipboard_FileVerifyingShort"), queued: Pane.t("Clipboard_FileQueued"),
    failed: Pane.t("Clipboard_FileFailed"), canceled: Pane.t("Clipboard_FileCanceled") }[f.state] ?? (f.error === "lan_only" ? Pane.t("Clipboard_FileLanOnly") : size(f.bytes)));
  function fileNote(c) {
    const items = c.items, dev = c.device ?? Pane.t("Clipboard_OtherDevice");
    const route = (r) => Pane.t(r === "relay" ? "Clipboard_FileRelay" : "Clipboard_FileLan");
    const ready = items.filter((f) => f.state === "ready").length;
    const run = items.filter((f) => RUNNING.has(f.state));
    if (run.length) {
      if (run.every((f) => f.state === "verifying")) return [Pane.t("Clipboard_FilesVerifying"), "check"];
      const total = items.reduce((n, f) => n + f.bytes, 0), done = items.reduce((n, f) => n + (f.state === "ready" ? f.bytes : RUNNING.has(f.state) ? f.done ?? 0 : 0), 0);
      const r = (items.find((f) => f.state === "transferring") ?? run[0]).route;
      return [Pane.t("Clipboard_FilesReceiving", pct(done, total), route(r)), r === "relay" ? "cloud" : "monitor"];
    }
    if (ready === items.length) return null;
    if (ready) return [Pane.t("Clipboard_FilesPartial", ready, items.length), "check"];
    const err = items.find((f) => f.error && f.error !== "canceled")?.error;
    if (err) return [Pane.t(ERRORS[err] ?? "Clipboard_FileError_Failed", dev), "warn", true];
    if (items.every((f) => f.state === "evicted")) return [Pane.t("Clipboard_FileEvicted"), "info"];
    const s = size(items.reduce((n, f) => n + f.bytes, 0));
    return items.every((f) => f.route === "relay") ? [Pane.t("Clipboard_FilesAvailableRelay", s), "cloud"] : [Pane.t("Clipboard_FilesAvailableLan", s), "monitor"];
  }
  function remoteFiles(c, q) {
    const lines = c.items.map((f) => {
      const tail = fileTail(f), bar = RUNNING.has(f.state) ? `<i class="file-bar"><i style="width:${f.state === "verifying" ? 100 : Math.min(100, (f.done ?? 0) * 100 / f.bytes)}%"></i></i>` : "";
      return `<span class="file-line${f.state === "ready" ? " ready" : ""}"><span class="file-name">${mark(f.name, q)}</span>` +
        `${f.state === "ready" ? `<span class="file-tail">${Pane.icon("check")}</span>` : tail ? `<span class="file-tail">${Pane.esc(tail)}</span>` : ""}${bar}</span>`;
    }).join("");
    const note = fileNote(c);
    return `<div class="clip-files remote">${lines}</div>` + (note ? `<div class="file-note${note[2] ? " warn" : ""}">${Pane.icon(note[1])}<span>${Pane.esc(note[0])}</span></div>` : "");
  }
  // 敏感条目（同 WinUI ClipRow.SensitiveKindName）：kind → 给人看的种类名；品牌名直写，不认识的按「敏感内容」
  const BRAND = { anthropic: "Anthropic", openai: "OpenAI", pane: "Pane", github: "GitHub", gitlab: "GitLab", aws: "AWS", google_api: "Google API", slack: "Slack",
    stripe: "Stripe", huggingface: "Hugging Face", npm: "npm", jwt: "JWT", webhook: "Webhook" };
  const kindName = (kind) => BRAND[kind] ?? Pane.t({ sk: "Clipboard_SensitiveKey", high_entropy: "Clipboard_SensitiveKey", private_key: "Clipboard_SensitivePrivateKey",
    connection_string: "Settings_Agent_TypeConnection", url_token: "Clipboard_SensitiveUrlToken" }[kind] ?? "Clipboard_SensitiveContent");
  const maskBody = (s) => `<div class="clip-mask"><span class="mask-kind">${Pane.esc(kindName(s.kind))}</span><span class="mask-hint">${Pane.esc(s.hint)}</span>` +
    (s.parts > 1 ? `<span class="mask-more">${Pane.esc(Pane.t("Clipboard_SensitiveMore", s.parts))}</span>` : "") + `</div>`;
  const summary = (c) => c.type === "files" && c.items && !c.files?.length ? (c.items.length > 1 ? Pane.t("Clipboard_FilesSummary", c.items[0].name, c.items.length) : c.items[0].name)
    : c.type === "files" ? (c.files.length > 1 ? Pane.t("Clipboard_FilesSummary", baseName(c.files[0]), c.files.length) : baseName(c.files[0]))
    : (c.text ?? "").replace(/\s+/g, " ").slice(0, 40);
  const hexToRgb = (hex) => { const m = /^#?([0-9a-f]{6})$/i.exec(hex.trim()); if (!m) return hex; const n = parseInt(m[1], 16); return `rgb(${n >> 16}, ${(n >> 8) & 255}, ${n & 255})`; };
  // 搜索框里的「#标签」「@电脑名」：拆成标签、电脑条件和普通关键词，都按开头匹配（打字时边打边筛），可以连用（@笔记本 #工作 会议）
  const parseQuery = (raw) => {
    const tags = [], devs = [], words = [];
    raw.trim().split(/\s+/).filter(Boolean).forEach((w) => {
      if (w.startsWith("#") && w.length > 1) tags.push(w.slice(1).toLowerCase());
      else if (w.startsWith("@") && w.length > 1) devs.push(w.slice(1).toLowerCase());
      else words.push(w);
    });
    return { tags, devs, q: words.join(" ").toLowerCase() };
  };

  function body(c, q) {
    switch (c.type) {
      case "image": {
        const m = /(\d+)×(\d+)/.exec(c.text || "");
        // 别的电脑来的图片：原图不在本机时在缩略图底部写一句状态（remote 不写：粘贴、打开时才下载）
        const st = { downloading: Pane.t("Clipboard_OriginalDownloading", c.size ?? ""), expired: Pane.t("Clipboard_OriginalExpired"),
          notsynced: Pane.t("Clipboard_OriginalNotSynced", c.device ?? ""), quota: Pane.t("Clipboard_OriginalQuota") }[c.original];
        return `<span class="clip-thumb${c.original === "expired" || c.original === "notsynced" ? " only-thumb" : ""}" style="background-image:${c.thumb};--ratio:${m ? m[1] / m[2] : 16 / 9}">` +
          (st ? `<span class="orig-state">${c.original === "downloading" ? '<i class="orig-spin"></i>' : Pane.icon("info")}${Pane.esc(st)}</span>` : "") + `</span>`;
      }
      case "files": if (c.items) return remoteFiles(c, q); return `<div class="clip-files">${c.files.map((f) => `<span>${mark(f, q)}</span>`).join("")}</div>`;
      case "color": return `<div class="clip-text" style="display:flex;align-items:center;gap:8px"><span style="width:16px;height:16px;border-radius:5px;background:${Pane.esc(c.text)};box-shadow:inset 0 0 0 1px rgb(0 0 0 / .15)"></span>${mark(c.text, q)}</div>`;
      case "code": return `<div class="clip-text mono">${mark(c.text, q)}</div>`;
      default: return `<div class="clip-text">${mark(c.text, q)}</div>`;
    }
  }

  class PaneClipboard extends HTMLElement {
    constructor() {
      super();
      this.items = [];
      this.tags = [];
      this.sourceIcon = () => null;
      this.features = { send: true, words: false };
      this.filter = "all";
      this.devices = [];
      this.view = [];
      this.numbered = [];
      this.sel = 0;
      this.pinOpen = false;
      this.frozen = null;
      this.mode = null;   // null | { kind: "menu" | "tags" | "edit", target, query（进来前的搜索词）, rows }
      this._hints = "button";
      this._pinned = false;
    }

    connectedCallback() { Pane.whenParsed(() => this.init()); }

    get hintsMode() { return this._hints; }
    set hintsMode(v) { this._hints = ["always", "off"].includes(v) ? v : "button"; if (this.built) { this.dataset.hints = this._hints; this.renderFoot(); } }

    // 钉住面板（2026-11-25）：只改按钮的样子和提示；粘贴后、点别处收不收起由页面（WinUI 是宿主）按它决定
    get pinned() { return this._pinned; }
    set pinned(v) { this._pinned = !!v; if (this.built) this.syncPin(); }
    syncPin() {
      const b = this.querySelector(".clip-pin-btn");
      b.classList.toggle("on", this._pinned);
      b.setAttribute("aria-pressed", String(this._pinned));
      b.title = Pane.t(this._pinned ? "Clipboard_UnpinPanelHint" : "Clipboard_PinPanelHint");
    }
    togglePinned() { this.pinned = !this._pinned; this.emit("pin-panel", null, { pinned: this._pinned }); }

    get notice() { return this._notice ?? null; }
    set notice(n) { this._notice = n || null; if (this.noticeEl) this.noticeEl.notice = this._notice; }

    init() {
      if (this.built || !this.isConnected) return;
      this.built = true;
      if (!this.getAttribute("aria-label")) this.setAttribute("aria-label", Pane.t("Common_Clipboard"));
      this.innerHTML =
        `<pane-notice hidden></pane-notice>` +
        `<header class="clip-head"><div class="clip-search">${Pane.icon("search")}<input type="text" autocomplete="off" spellcheck="false"></div>` +
        `<button type="button" class="icon-btn clip-pin-btn" aria-pressed="false" aria-label="${Pane.esc(Pane.t("Clipboard_PinPanel"))}">${Pane.icon("pin")}</button>` +
        `<button type="button" class="icon-btn clip-hints-btn" aria-label="${Pane.esc(Pane.t("Clipboard_KeyHints"))}">${Pane.icon("keyboard")}</button></header>` +
        `<div class="clip-hints-pop glass" role="tooltip"></div>` +
        `<div class="chips" role="tablist"></div>` +
        `<div class="clip-list-wrap"><div class="clip-list"></div></div>` +
        `<footer class="panel-foot"></footer>` +
        `<div class="clip-grip top" title="${Pane.esc(Pane.t("Clipboard_ResizeHint"))}"></div><div class="clip-grip bottom" title="${Pane.esc(Pane.t("Clipboard_ResizeHint"))}"></div>` +
        `<div class="clip-grip left" title="${Pane.esc(Pane.t("Clipboard_ResizeWidthHint"))}"></div><div class="clip-grip right" title="${Pane.esc(Pane.t("Clipboard_ResizeWidthHint"))}"></div>`;
      this.noticeEl = this.querySelector("pane-notice");
      if (this._notice) this.noticeEl.notice = this._notice;
      this.input = this.querySelector("input");
      this.list = this.querySelector(".clip-list");
      this.chips = this.querySelector(".chips");
      this.hl = Pane.highlight(this.list);

      this.chips.addEventListener("click", (e) => {
        const b = e.target.closest(".chip");
        if (!b || this.mode) return;
        this.filter = b.dataset.f;
        this.render();
        this.input.focus({ preventScroll: true });
      });
      this.input.addEventListener("input", () => (this.mode?.kind === "tags" ? this.renderTags() : this.mode?.kind === "menu" ? this.leaveMode(true) : this.render()));
      this.input.addEventListener("keydown", (e) => { if (this.handleKey(e)) e.stopPropagation(); });
      this.list.addEventListener("mousemove", (e) => {
        if (this.mode?.kind === "edit") return;
        const el = e.target.closest("[data-idx]");
        if (el && +el.dataset.idx !== this.sel) this.select(+el.dataset.idx);
      });
      this.list.addEventListener("click", (e) => this.onClick(e));
      this.list.addEventListener("contextmenu", (e) => {
        const el = e.target.closest(".clip-item[data-idx]");
        if (!el || this.mode) return;
        e.preventDefault();
        this.select(+el.dataset.idx);
        this.openMenu();
      });
      // 拖出条目（HTML 拖放演示）：交出文字或文件名；没收到的远端内容、编辑中不能拖
      this.list.addEventListener("dragstart", (e) => {
        const c = this.dragItem(e.target.closest?.(".clip-item[data-idx]"));
        if (!c) { e.preventDefault(); return; }
        this.dragged = c;
        e.dataTransfer.effectAllowed = "copy";
        e.dataTransfer.setData("text/plain", c.type === "files" ? (c.files ?? []).join("\n") : c.type === "image" ? `${c.text ?? ""}.png` : c.text ?? "");
        this.classList.add("dragging-out");
      });
      this.list.addEventListener("dragend", (e) => {
        this.classList.remove("dragging-out");
        if (this.dragged && e.dataTransfer.dropEffect !== "none") this.emit("dragged-out", this.dragged);
        this.dragged = null;
      });
      this.initGrips();
      this.initHints();
      this.initMove();
      this.querySelector(".clip-pin-btn").addEventListener("click", () => this.togglePinned());
      this.syncPin();
      new ResizeObserver(() => this.refresh()).observe(this.list);
      this.renderChips();
      this.render();
    }

    dragItem(el) {
      const c = el && !this.mode ? this.view?.[+el.dataset.idx] : null;
      return c && c !== MORE && !(c.items && !c.items.some((f) => f.state === "ready")) && !(c.type === "image" && c.original) ? c : null;
    }
    emit(type, item, extra = {}) { this.dispatchEvent(new CustomEvent(type, { bubbles: true, detail: { item, ...extra } })); }

    reset() {
      if (!this.built) return;
      this.mode = null;
      this.pinOpen = false;
      this.pinned = false;   // 钉住只在这次打开期间有效
      this.input.value = "";
      this.renderChips();
      this.render();
      this.input.focus({ preventScroll: true });
    }

    add(item) {
      this.items = this.items.filter((c) => !(c.type === item.type && c.text === item.text && !c.pinned && !c.tags?.length));
      this.items.unshift({ id: Date.now(), ago: 0, ...item });
      if (!this.mode) this.render();
    }

    // JSON 工具（features.json = 判断内容像不像 JSON 的函数）：像 JSON 的条目行尾按钮和 Ctrl+B 换成打开 JSON 工具，分词留在操作列表
    canJson(c) { return !!this.features.json && c && c !== MORE && c.type === "text" && !!c.text?.trim() && !this.masked(c); }
    likeJson(c) { return this.canJson(c) && this.features.json(c.text); }
    canSplit(c) { return this.features.words && c && c !== MORE && c.type === "text" && !!c.text?.trim() && !this.masked(c); }
    // 敏感条目只在 Agent 接口启用时打码（同 WinUI ClipRow.IsSensitive）
    masked(c) { return !!(this.features.vault && c && c !== MORE && c.sensitive?.on); }
    // 标记（同 WinUI ClipboardSample.SetSensitive / 任务 200 6.1）：true 标为敏感、false 取消、null 恢复自动识别的结果
    setSensitive(c, on) {
      if (!("autoSensitive" in c)) c.autoSensitive = c.sensitive && c.sensitive.manual == null ? c.sensitive : null;
      const was = c.autoSensitive;
      c.sensitive = on === null ? was : { ...(was ?? { kind: "manual", hint: "••••", parts: 0 }), on, manual: on };
    }
    canEdit(c) { return c && c !== MORE && TEXTY.has(c.type) && !this.masked(c); }
    tagDef(name) { return this.tags.find((t) => t.name === name); }

    // ---------------- 筛选条：类型 + 分隔 + 各个标签（多了横向滚动） ----------------
    renderChips() {
      const typeChips = FILTERS.map(([k, key]) => `<button type="button" class="chip" role="tab" data-f="${k}">${Pane.esc(Pane.t(key))}</button>`).join("");
      const tagChips = this.tags.map((t) => `<button type="button" class="chip tag-chip" role="tab" data-f="tag:${Pane.esc(t.name)}">${t.color ? `<i class="tag-dot" style="--tag:var(--tag-${t.color})"></i>` : ""}${Pane.esc(t.name)}</button>`).join("");
      // 设备组：同一账号有两台以上电脑（含本机）时才出现，排在类型后、标签前
      const devChips = this.devices.length ? `<span class="chip-sep" aria-hidden="true"></span>` + [Pane.t("Clipboard_ThisDevice"), ...this.devices]
        .map((d, i) => `<button type="button" class="chip dev-chip" role="tab" data-f="dev:${i ? Pane.esc(d) : ""}">${Pane.icon("monitor")}${Pane.esc(d)}</button>`).join("") : "";
      this.chips.innerHTML = typeChips + devChips + (this.tags.length ? `<span class="chip-sep" aria-hidden="true"></span>${tagChips}` : "");
      this.chipHl = Pane.highlight(this.chips);
      if (this.filter.startsWith("tag:") && !this.tagDef(this.filter.slice(4))) this.filter = "all";
      if (this.filter.startsWith("dev:") && this.filter !== "dev:" && !this.devices.includes(this.filter.slice(4))) this.filter = "all";
    }

    syncChips(animate = true) {
      this.chips.querySelectorAll(".chip").forEach((b) => b.setAttribute("aria-selected", b.dataset.f === this.filter));
      const on = [...this.chips.querySelectorAll(".chip")].find((b) => b.dataset.f === this.filter);
      this.chipHl.move(on, animate);
      if (on) {
        const l = on.offsetLeft, r = l + on.offsetWidth, c = this.chips;
        if (l < c.scrollLeft + 16) c.scrollTo({ left: l - 16, behavior: "smooth" });
        else if (r > c.scrollLeft + c.clientWidth - 16) c.scrollTo({ left: r - c.clientWidth + 16, behavior: "smooth" });
      }
      this.chips.classList.toggle("inert", !!this.mode);
    }

    // ---------------- 列表 ----------------
    render(keepSel = false) {
      if (!this.built) return;
      this.mode = null;
      this.classList.remove("in-mode");
      this.input.placeholder = Pane.t("Clipboard_SearchPlaceholder");
      const { tags: qTags, devs: qDevs, q } = parseQuery(this.input.value);
      const devFilter = this.filter.startsWith("dev:") ? this.filter.slice(4) : null;   // "" = 本机
      const devName = (c) => c.device ?? Pane.t("Clipboard_ThisDevice");
      const tagFilter = this.filter.startsWith("tag:") ? this.filter.slice(4) : null;
      const was = keepSel ? this.view[this.sel] : null;
      if (!keepSel) this.frozen = null;
      const inPins = (c) => !tagFilter && (this.frozen?.get(c.id)?.pin ?? !!c.pinned);
      const match = this.items.filter((c) => {
        if (this.filter === "pinned" && !(this.frozen?.get(c.id)?.pin ?? !!c.pinned)) return false;
        if (this.filter === "text" && !TEXTY.has(c.type)) return false;
        if (this.filter === "image" && c.type !== "image") return false;
        if (this.filter === "files" && c.type !== "files") return false;
        if (tagFilter && !c.tags?.includes(tagFilter)) return false;
        if (devFilter !== null && (c.device ?? "") !== devFilter) return false;
        if (qDevs.some((d) => !devName(c).toLowerCase().startsWith(d))) return false;
        if (qTags.some((t) => !c.tags?.some((n) => n.toLowerCase().startsWith(t)))) return false;
        if (!q) return true;
        return ((c.files ? c.files.join(" ") : c.text) + " " + c.source).toLowerCase().includes(q);
      });
      const ord = (c) => this.frozen?.get(c.id)?.order ?? -1;
      match.sort((a, b) => (inPins(b) - inPins(a)) || (ord(a) - ord(b)) || (a.ago - b.ago));
      const pins = match.filter(inPins), line = match.filter((c) => !inPins(c));
      this.frozen = new Map(match.map((c, i) => [c.id, { order: i, pin: this.frozen?.get(c.id)?.pin ?? !!c.pinned }]));
      const searching = !!(q || qTags.length || qDevs.length);
      const fold = !searching && this.filter !== "pinned" && pins.length > PIN_PEEK;
      this.view = [...(fold && !this.pinOpen ? pins.slice(0, PIN_PEEK) : pins), ...(fold ? [MORE] : []), ...line];
      this.numbered = (this.filter === "pinned" ? pins : line).slice(0, 9);

      let html = "", last = "";
      this.view.forEach((c, idx) => {
        if (c === MORE) {
          html += `<div class="more-row" data-idx="${idx}" aria-expanded="${this.pinOpen}">${Pane.icon("chev-d")}<span>${Pane.esc(this.pinOpen ? Pane.t("Common_Collapse") : Pane.t("Clipboard_MorePinned", pins.length - PIN_PEEK))}</span></div>`;
          return;
        }
        // 按标签筛选时不分已固定 / 时间线，组名写标签名
        const group = tagFilter ? "#" + tagFilter : inPins(c) ? Pane.t("Clipboard_Pinned") : c.ago < 1440 ? Pane.t("Clipboard_Today") : Pane.t("Clipboard_Earlier");
        if (group !== last) { html += `<div class="group-label">${Pane.esc(group)}</div>`; last = group; }
        html += this.itemHtml(c, idx, q);
      });
      if (!this.view.length) html = `<div class="empty-hint">${Pane.esc(Pane.t(tagFilter ? "Clipboard_TagEmpty" : "Clipboard_NoMatches"))}</div>`;
      this.list.innerHTML = html;
      this.list.prepend(this.hl.el);
      this.syncChips();
      if (!keepSel) this.list.scrollTop = 0;
      this.renderFoot();
      const first = searching || tagFilter || !line.length ? 0 : this.view.length - line.length;
      const keep = was ? this.view.indexOf(was) : -1;
      this.select(keep >= 0 ? keep : keepSel ? Math.min(this.sel, this.view.length - 1) : first);
    }

    itemHtml(c, idx, q, editing = false) {
      const app = this.sourceIcon(c.source);
      const src = app ? `<span class="src" style="background:linear-gradient(160deg, ${app.color[0]}, ${app.color[1]})">${Pane.icon(app.icon)}</span>` : "";
      const n = this.numbered.indexOf(c) + 1;
      const hot = n && !editing ? Pane.keysHtml("Alt+" + n).replace('class="kcombo"', 'class="kcombo hot"') : "";
      const actions = editing ? "" :
        (c.items && (fileActive(c) || fileCanFetch(c)) ? `<button type="button" class="icon-btn" data-a="fetch" title="${Pane.esc(Pane.t(fileActive(c) ? "Clipboard_FileCancel" : fileRetry(c) ? "Common_Retry" : "Clipboard_FileFetch"))}">${Pane.icon(fileActive(c) ? "stop" : fileRetry(c) ? "refresh" : "download")}</button>` : "") +
        (this.features.send && !this.masked(c) ? `<button type="button" class="icon-btn" data-a="send" title="${Pane.esc(Pane.t("Clipboard_SendToLauncherHint"))}">${Pane.icon("R")}</button>` : "") +
        (this.likeJson(c) ? `<button type="button" class="icon-btn" data-a="json" title="${Pane.esc(Pane.t("Json_OpenHint"))}">${Pane.icon("braces")}</button>`
          : this.canSplit(c) ? `<button type="button" class="icon-btn" data-a="words" title="${Pane.esc(Pane.t("Words_OpenHint"))}">${Pane.icon("words")}</button>` : "") +
        `<button type="button" class="icon-btn${c.pinned ? " on" : ""}" data-a="pin" title="${Pane.esc(Pane.t(c.pinned ? "Clipboard_UnpinHint" : "Clipboard_PinHint"))}">${Pane.icon("pin")}</button>` +
        `<button type="button" class="icon-btn" data-a="del" title="${Pane.esc(Pane.t("Common_Delete"))}">${Pane.icon("close")}</button>`;
      // 说明行：图钉、来源、时间，然后是「带格式」和标签（最多露 2 个，其余 +N）
      const tags = c.tags ?? [];
      const tagHtml = tags.slice(0, TAG_SHOW).map((name) => {
        const d = this.tagDef(name);
        return `<span class="clip-tag">${d?.color ? `<i class="tag-dot" style="--tag:var(--tag-${d.color})"></i>` : ""}${Pane.esc(name)}</span>`;
      }).join("") + (tags.length > TAG_SHOW ? `<span class="clip-tag more">+${tags.length - TAG_SHOW}</span>` : "");
      const rich = c.rich ? `<span class="clip-tag rich" title="${Pane.esc(Pane.t("Clipboard_RichHint"))}">${Pane.esc(Pane.t("Clipboard_RichMark"))}</span>` : "";
      const masked = this.masked(c);
      const content = editing ? this.editorHtml(c) : masked ? maskBody(c.sensitive) : body(c, q);
      return `<div class="clip-item${editing ? " is-editing" : ""}${masked ? " is-masked" : ""}" data-idx="${idx}"${editing ? "" : ' draggable="true"'}><div class="clip-type">${Pane.icon(masked ? "lock" : TYPE_ICON[c.type] ?? "text")}</div><div class="clip-body">${content}` +
        (editing ? "" : `<div class="clip-meta">${c.pinned ? `<span class="pin">${Pane.icon("pin")}</span>` : ""}${src}<span class="meta-text">${Pane.esc(c.source)} · ${c.device ? `<span class="meta-dev">${Pane.icon("monitor")}${Pane.esc(c.device)}</span> · ` : ""}${c.type === "image" ? Pane.esc(c.text) + " · " : ""}${ago(c.ago)}</span>${rich}${tagHtml}` +
        `<div class="clip-end">${hot}<div class="clip-actions">${actions}</div></div></div>`) + `</div></div>`;
    }

    // 按键提示：底栏（常驻时）和键盘按钮的浮层（收起时）用同一份内容；浮层地方够，平时那组列全，底栏只列最常用的五项
    hintItems(full) {
      const m = this.mode?.kind;
      if (m || !full) return null;
      return [["↑ ↓", "Clipboard_Select"], ["Enter", "Common_Paste"], ["Shift+Enter", this.shiftLabel()], ["Alt+1~9", "Clipboard_QuickPaste"], ["Ctrl+K", "Launcher_MoreActions"],
        ...(this.features.send ? [["Tab", "Clipboard_SendToLauncher"]] : []), ["Ctrl+C", "Common_Copy"], ["Ctrl+T", "Clipboard_Tags"], ["Ctrl+E", "Common_Edit"], ["Ctrl+P", "Clipboard_Pin"],
        ...(this.features.words ? [["Ctrl+B", "Words_Open"]] : []), ["Ctrl+Shift+P", "Clipboard_PinPanel"]];
    }
    initHints() {
      this.dataset.hints = this._hints;
      const btn = this.querySelector(".clip-hints-btn"), pop = this.querySelector(".clip-hints-pop");
      let timer = 0;
      const show = (on) => { clearTimeout(timer); timer = setTimeout(() => pop.classList.toggle("open", on), on ? 200 : 120); };
      [btn, pop].forEach((el) => { el.addEventListener("mouseenter", () => show(true)); el.addEventListener("mouseleave", () => show(false)); });
      btn.addEventListener("click", () => { clearTimeout(timer); pop.classList.toggle("open"); });
    }

    renderFoot() {
      const pop = this.querySelector(".clip-hints-pop");
      const full = this.hintItems(true);
      if (pop) pop.innerHTML = `<pane-hints>${(full ?? this.footItems()).map(([k, key]) => `<pane-hint keys="${k}" label-key="${key}"></pane-hint>`).join("")}</pane-hints>`;
      const items = this.footItems();
      const html = `<pane-hints>${items.map(([k, key]) => `<pane-hint keys="${k}" label-key="${key}"></pane-hint>`).join("")}</pane-hints>`;
      const foot = this.querySelector(".panel-foot");
      if (foot.dataset.html !== html) { foot.innerHTML = html; foot.dataset.html = html; }
    }
    footItems() {
      const m = this.mode?.kind;
      const items =
        m === "menu" ? [["↑ ↓", "Clipboard_Select"], ["Enter", "Common_Execute"], ["1~9", "Clipboard_RunNumber"], ["Esc", "Common_Back"]]
        : m === "tags" ? [["↑ ↓", "Clipboard_Select"], ["Enter", "Clipboard_TagToggle"], ["Esc", "Common_Done"]]
        : m === "edit" ? [["Ctrl+S", "Common_Save"], ["Ctrl+Enter", "Clipboard_SaveAndPaste"], ["Esc", "Clipboard_Discard"]]
        // 平时只放最常用的几项，控制在两行；标签、固定、编辑、分词的快捷键都写在 Ctrl+K 操作列表的每一行上
        : [["Enter", "Common_Paste"], ["Shift+Enter", this.shiftLabel()], ["Alt+1~9", "Clipboard_QuickPaste"], ["Ctrl+K", "Launcher_MoreActions"],
          ...(this.features.send ? [["Tab", "Clipboard_SendToLauncher"]] : [])];
      return items;
    }
    // Shift+Enter 按选中的类型说清楚做什么：文件是「粘贴路径」，其余是「纯文本」
    shiftLabel() { return this.view[this.sel]?.type === "files" ? "Clipboard_PastePath" : "Clipboard_PlainText"; }

    select(i) {
      if (!this.view.length) { this.hl.hide(); return; }
      this.sel = (i + this.view.length) % this.view.length;
      this.list.querySelectorAll("[data-idx]").forEach((el) => el.classList.toggle("is-selected", +el.dataset.idx === this.sel));
      const el = this.list.querySelector(`[data-idx="${this.sel}"]`);
      this.hl.move(el);
      el?.scrollIntoView({ block: "nearest" });
      if (!this.mode) this.renderFoot();
    }

    refresh() {
      if (!this.built) return;
      if (this.view.length) this.hl.move(this.list.querySelector(`[data-idx="${this.sel}"]`), false);
      this.syncChips(false);
    }

    onClick(e) {
      const el = e.target.closest("[data-idx]");
      if (!el) return;
      if (this.mode?.kind === "edit") {
        const a = e.target.closest("[data-edit]")?.dataset.edit;
        if (a) this.finishEdit(a === "save" ? "save" : a === "paste" ? "paste" : null);
        return;
      }
      const c = this.view[+el.dataset.idx];
      if (this.mode?.kind === "menu") { this.runMenu(c); return; }
      if (this.mode?.kind === "tags") { this.toggleTag(c); return; }
      if (c === MORE) { this.toggleMore(); return; }
      const a = e.target.closest("[data-a]")?.dataset.a;
      if (a === "send") this.emit("send", c);
      else if (a === "fetch") this.fileAction(c);
      else if (a === "words") this.emit("words", c);
      else if (a === "json") this.emit("json", c);
      else if (a === "pin") this.togglePin(c);
      else if (a === "del") this.remove(c, el);
      else this.paste(c, false);
    }

    toggleMore() {
      this.pinOpen = !this.pinOpen;
      this.render(true);
      if (this.pinOpen) this.select(PIN_PEEK);
    }

    // 别的电脑来的文件：在途就取消，否则开始获取。演示：逐项约 3 秒收完，能直传 / 中转的照原来的路，lan_only 等原因的不开始
    fileAction(c) {
      if (fileActive(c)) { clearInterval(c.timer); c.timer = null; c.items.forEach((f) => { if (RUNNING.has(f.state)) { f.state = "canceled"; f.done = 0; } }); this.render(true); return; }
      const todo = c.items.filter(startable);
      if (!todo.length) return;
      todo.forEach((f) => { f.state = "queued"; f.error = null; f.done = 0; if (f.route === "none") f.route = "lan"; });
      this.render(true);
      c.timer = setInterval(() => {
        const f = todo.find((x) => x.state !== "ready");
        if (!f) { clearInterval(c.timer); c.timer = null; return; }
        if (f.state === "verifying") { f.state = "ready"; c.files = c.items.filter((x) => x.state === "ready").map((x) => x.name); }
        else { f.state = "transferring"; f.done = Math.min(f.bytes, (f.done ?? 0) + f.bytes / 12); if (f.done >= f.bytes) f.state = "verifying"; }
        if (!this.mode) this.render(true);
      }, 250);
    }

    paste(c, plain) {
      if (!c) return;
      if (c === MORE) { this.toggleMore(); return; }
      // 别的电脑来的文件一项都没收到：不粘贴，开始获取，面板留着看进度
      if (c.items && !c.items.some((f) => f.state === "ready")) { if (!fileActive(c)) this.fileAction(c); return; }
      this.emit("paste", c, { plain });
      c.ago = 0;
      this.render();
    }

    // 只复制（issue 127）：写回剪贴板、不粘贴；同粘贴挪到最前（「粘贴后移到最前」），别的电脑来的文件一项都没收到时同样先获取
    copy(c) {
      if (!c || c === MORE) return;
      if (c.items && !c.items.some((f) => f.state === "ready")) { if (!fileActive(c)) this.fileAction(c); return; }
      this.emit("copy", c);
      c.ago = 0;
      this.render();
    }

    togglePin(c) {
      if (!c || c === MORE) return;
      c.pinned = !c.pinned;
      this.render(true);
      this.emit("pin", c);
    }

    remove(c, el) {
      el.style.transition = "opacity var(--dur-fast) var(--ease-smooth), transform var(--dur-fast) var(--ease-smooth)";
      el.style.opacity = "0";
      el.style.transform = "translateX(24px)";
      this.hl.hide();
      setTimeout(() => { this.items = this.items.filter((x) => x !== c); this.render(true); this.emit("delete", c); }, 140 * Pane.motion());
    }

    // ---------------- 就地模式的共用部分：进来时记住搜索词，退出时还原、选回这一条 ----------------
    enterMode(kind, target, rows) {
      if (!this.mode) this.saved = { query: this.input.value, scroll: this.list.scrollTop };
      this.mode = { kind, target };
      this.classList.add("in-mode");
      this.view = rows;
      return this.mode;
    }
    leaveMode(keepTyping = false) {
      if (!this.mode) return;
      const target = this.mode.target;
      const typed = this.input.value;
      this.mode = null;
      this.input.value = keepTyping ? typed : this.saved?.query ?? "";
      this.render(false);
      if (!keepTyping) {
        const i = this.view.indexOf(target);
        if (i >= 0) this.select(i);
      }
      this.input.focus({ preventScroll: true });
    }
    drawRows(label, rows, extra = "") {
      this.list.innerHTML = `<div class="group-label">${Pane.esc(label)}</div>` + rows.join("") + extra;
      this.list.prepend(this.hl.el);
      this.list.scrollTop = 0;
      this.syncChips();
      this.renderFoot();
    }

    // ---------------- 操作列表（Ctrl+K / 右键） ----------------
    menuFor(c) {
      const a = (id, key, icon, keys) => ({ id, title: Pane.t(key), icon, keys });
      const out = [];
      const copy = a("copy", "Common_Copy", "copy", "Ctrl+C");   // 只复制、不粘贴（issue 127）：紧跟在 Enter / Shift+Enter 两种粘贴后面
      if (c.type === "files") {
        if (fileActive(c)) out.push(a("file-cancel", "Clipboard_FileCancel", "stop"));
        else if (fileCanFetch(c)) out.push(fileRetry(c) ? a("file-fetch", "Common_Retry", "refresh") : a("file-fetch", "Clipboard_FileFetch", "download"));
        out.push(a("paste", "Clipboard_PasteFiles", "paste", "Enter"), a("paste-path", "Clipboard_PastePath", "text", "Shift+Enter"), copy, a("paste-name", "Clipboard_PasteFileName", "file-name"));
        if (c.files?.length === 1 && !c.items) out.push(a("open", c.folder ? "Clipboard_OpenFolder" : "Common_Open", c.folder ? "folder-open" : "external"));
        out.push(a("reveal", "Clipboard_RevealInExplorer", "folder"));
      } else if (c.type === "image") {
        out.push(a("paste", "Common_Paste", "paste", "Enter"), copy, a("paste-file", "Clipboard_PasteAsFile", "file-image"), a("save-as", "Common_SaveAs", "save"));
      } else {
        out.push(a("paste", "Common_Paste", "paste", "Enter"));
        if (c.rich) out.push(a("paste-plain", "Clipboard_PastePlain", "text", "Shift+Enter"));
        out.push(copy);
        if (c.type === "link") out.push(a("open-link", "Clipboard_OpenLink", "external"));
        if (c.type === "color") out.push(a("paste-hex", "Clipboard_PasteHex", "hash"), a("paste-rgb", "Clipboard_PasteRgb", "palette"));
        if (!this.masked(c)) out.push(a("edit", "Common_Edit", "pencil", "Ctrl+E"));   // 打码的条目不展开正文
        const json = this.likeJson(c);
        if (json) out.push(a("json", "Module_Json_Name", "braces", "Ctrl+B"));
        if (this.canSplit(c)) out.push(a("words", "Words_Open", "words", json ? "" : "Ctrl+B"));
        if (!json && this.canJson(c)) out.push(a("json", "Module_Json_Name", "braces"));
        if (this.features.vault && c.text?.trim()) out.push(a("vault", "Clipboard_SaveToVault", "lock"));   // Agent 接口启用时才有：打开设置「Agent 接口」，在添加表单里选片段、存入
      }
      // 标为敏感 / 取消敏感 / 恢复自动识别（Agent 接口启用时）
      if (this.features.vault) {
        out.push(this.masked(c) ? a("unmark", "Clipboard_UnmarkSensitive", "eye") : a("mark", "Clipboard_MarkSensitive", "eye-off"));
        if (c.sensitive?.manual != null) out.push(a("auto-sensitive", "Clipboard_AutoSensitive", "undo"));
      }
      if (this.features.send && !this.masked(c)) out.push(a("send", "Clipboard_SendToLauncher", "R", "Tab"));
      out.push(a("tags", "Clipboard_TagsAction", "tag", "Ctrl+T"), a("pin", c.pinned ? "Clipboard_Unpin" : "Clipboard_Pin", c.pinned ? "pin-off" : "pin", "Ctrl+P"), a("delete", "Common_Delete", "trash"));
      return out;
    }
    openMenu() {
      const c = this.view[this.sel];
      if (!c || c === MORE || this.mode) return;
      const rows = this.menuFor(c);
      this.enterMode("menu", c, rows);
      this.drawRows(this.masked(c) ? Pane.t("Clipboard_SensitiveSummary", kindName(c.sensitive.kind), c.sensitive.hint) : summary(c), rows.map((r, i) =>
        `<div class="clip-op${r.id === "delete" ? " danger" : ""}" data-idx="${i}"><span class="clip-op-ic">${Pane.icon(r.icon)}</span><span class="clip-op-t">${Pane.esc(r.title)}</span>` +
        `<span class="clip-op-k">${r.keys ? `<span class="key-text">${Pane.esc(r.keys)}</span>` : ""}${i < 9 ? Pane.keysHtml(String(i + 1)) : ""}</span></div>`));
      this.select(0);
    }
    runMenu(r) {
      const c = this.mode.target;
      switch (r.id) {
        case "file-fetch": case "file-cancel": this.leaveMode(); this.fileAction(c); return;
        case "paste": this.mode = null; this.paste(c, false); return;
        case "paste-plain": case "paste-path": this.mode = null; this.paste(c, true); return;
        case "copy": this.mode = null; this.input.value = this.saved?.query ?? ""; this.copy(c); return;
        case "edit": this.leaveMode(); this.startEdit(c); return;
        case "tags": this.openTags(c); return;
        case "words": case "json": this.emit(r.id, c); this.leaveMode(); return;
        case "send": this.mode = null; this.emit("send", c); return;
        case "mark": case "unmark": case "auto-sensitive": this.setSensitive(c, r.id === "auto-sensitive" ? null : r.id === "mark"); this.leaveMode(); return;
        case "pin": c.pinned = !c.pinned; this.emit("pin", c); this.leaveMode(); return;
        case "delete": this.mode = null; this.items = this.items.filter((x) => x !== c); this.render(); this.emit("delete", c); return;
        default: this.emit("action", c, { action: r.id }); this.leaveMode();
      }
    }

    // ---------------- 标签选择（Ctrl+T 或操作列表里的「标签…」）：搜索框就地变成标签输入 ----------------
    openTags(c) {
      c = c ?? this.view[this.sel];
      if (!c || c === MORE) return;
      if (this.mode?.kind !== "tags") {
        this.enterMode("tags", c, []);
        this.input.value = "";
        this.sel = 0;
      }
      this.input.placeholder = Pane.t("Clipboard_TagSearchPlaceholder");
      this.input.focus({ preventScroll: true });
      this.renderTags();
    }
    renderTags() {
      const c = this.mode.target, typed = this.input.value.trim().replace(/^#/, "");
      const low = typed.toLowerCase();
      const count = (name) => this.items.filter((x) => x.tags?.includes(name)).length;
      const shown = this.tags.filter((t) => t.name.toLowerCase().includes(low));
      const rows = shown.map((t) => ({ tag: t }));
      if (typed && !this.tags.some((t) => t.name.toLowerCase() === low)) rows.unshift({ create: typed });
      this.view = rows;
      const html = rows.map((r, i) => {
        if (r.create) return `<div class="clip-op" data-idx="${i}"><span class="clip-op-ic">${Pane.icon("plus")}</span><span class="clip-op-t">${Pane.esc(Pane.t("Clipboard_NewTag", r.create))}</span><span class="clip-op-k"></span></div>`;
        const on = c.tags?.includes(r.tag.name);
        return `<div class="clip-op is-tag${on ? " on" : ""}" data-idx="${i}"><span class="clip-op-ic">${r.tag.color ? `<i class="tag-dot lg" style="--tag:var(--tag-${r.tag.color})"></i>` : Pane.icon("tag")}</span>` +
          `<span class="clip-op-t">${Pane.esc(r.tag.name)}<span class="clip-op-s">${Pane.esc(Pane.t("Clipboard_TagCount", count(r.tag.name)))}</span></span><span class="clip-op-k">${on ? Pane.icon("check") : ""}</span></div>`;
      }).join("");
      const empty = !rows.length ? `<div class="empty-hint">${Pane.esc(Pane.t("Clipboard_NoTags"))}</div>` : "";
      this.drawRows(Pane.t("Clipboard_TagTarget", summary(c)), [html], empty + `<div class="clip-note">${Pane.icon("info")}<span>${Pane.esc(Pane.t("Clipboard_TagKeepHint"))}</span></div>`);
      this.select(Math.min(this.sel, Math.max(0, rows.length - 1)));
      if (!rows.length) this.hl.hide();
    }
    toggleTag(r) {
      if (!r) return;
      const c = this.mode.target;
      let name;
      if (r.create) {
        name = r.create;
        const tag = { name, color: null };
        this.tags = [...this.tags, tag];
        this.renderChips();
        this.emit("tag-created", c, { tag });
        this.input.value = "";
      } else name = r.tag.name;
      const has = c.tags?.includes(name);
      c.tags = has ? c.tags.filter((n) => n !== name) : [...(c.tags ?? []), name];
      this.emit("tags", c, { tags: c.tags });
      const keep = this.sel;
      this.renderTags();
      this.select(r.create ? this.view.findIndex((x) => x.tag?.name === name) : keep);
    }

    // ---------------- 编辑（Ctrl+E，只给文字类）：这一条原地展开成编辑框 ----------------
    editorHtml(c) {
      return `<textarea class="clip-editor${c.type === "code" ? " mono" : ""}" spellcheck="false" rows="3">${Pane.esc(c.text)}</textarea>` +
        `<div class="clip-edit-bar">${c.rich ? `<span class="clip-edit-note">${Pane.esc(Pane.t("Clipboard_EditRichNote"))}</span>` : "<span></span>"}` +
        `<div class="btn-row"><button type="button" class="btn inline" data-edit="cancel">${Pane.esc(Pane.t("Clipboard_Discard"))}</button>` +
        `<button type="button" class="btn inline" data-edit="save">${Pane.esc(Pane.t("Common_Save"))}</button>` +
        `<button type="button" class="btn inline primary" data-edit="paste">${Pane.esc(Pane.t("Clipboard_SaveAndPaste"))}</button></div></div>`;
    }
    startEdit(c) {
      c = c ?? this.view[this.sel];
      if (!this.canEdit(c) || this.mode) return;
      const idx = this.view.indexOf(c);
      const el = this.list.querySelector(`[data-idx="${idx}"]`);
      if (!el) return;
      this.saved = { query: this.input.value, scroll: this.list.scrollTop };
      this.mode = { kind: "edit", target: c };
      this.classList.add("in-mode");
      el.outerHTML = this.itemHtml(c, idx, "", true);
      const row = this.list.querySelector(`[data-idx="${idx}"]`);
      const ta = row.querySelector("textarea");
      const fit = () => { ta.style.height = "auto"; ta.style.height = Math.min(240, ta.scrollHeight + 2) + "px"; this.hl.move(row, false); };
      ta.addEventListener("input", fit);
      ta.addEventListener("keydown", (e) => { if (this.handleKey(e)) e.stopPropagation(); });
      fit();
      this.syncChips();
      this.renderFoot();
      this.hl.move(row);
      row.scrollIntoView({ block: "nearest" });
      ta.focus();
      ta.setSelectionRange(ta.value.length, ta.value.length);
    }
    finishEdit(how) {
      const c = this.mode.target;
      const ta = this.list.querySelector(".clip-editor");
      if (how && ta) {
        const text = ta.value;
        if (text !== c.text) { c.text = text; c.rich = false; }
        this.emit("edit", c, { text, paste: how === "paste" });
      }
      if (how === "paste") { this.mode = null; this.input.value = this.saved?.query ?? ""; this.paste(c, false); return; }
      this.leaveMode();
    }

    // ---------------- 拖动上下边缘改高度、左右边缘改宽度（issue 124），松手记住；双击恢复默认 ----------------
    initGrips() {
      try { const h = +localStorage.getItem(STORE); if (h) this.style.height = this.clampH(h) + "px"; } catch { }
      try { const w = +localStorage.getItem(STORE_W); if (w) this.style.width = this.clampW(w) + "px"; } catch { }
      this.querySelectorAll(".clip-grip.left, .clip-grip.right").forEach((g) => this.initWidthGrip(g));
      this.querySelectorAll(".clip-grip.top, .clip-grip.bottom").forEach((g) => {
        const top = g.classList.contains("top");
        g.addEventListener("pointerdown", (e) => {
          if (e.button !== 0) return;
          e.preventDefault();
          g.setPointerCapture(e.pointerId);
          const r = this.getBoundingClientRect(), y0 = e.clientY, top0 = r.top;
          // 拖动期间统一按「上边 + 高度」定位（页面可能是贴底排的），松手后也保持这个位置
          this.style.top = top0 + "px";
          this.style.bottom = "auto";
          this.classList.add("resizing");
          const move = (ev) => {
            const dy = ev.clientY - y0;
            let h = top ? r.height - dy : r.height + dy;
            h = this.clampH(h, top ? top0 + r.height : null);
            this.style.height = h + "px";
            if (top) this.style.top = top0 + r.height - h + "px";
            this.refresh();
          };
          const up = () => {
            g.removeEventListener("pointermove", move);
            this.classList.remove("resizing");
            const h = Math.round(this.getBoundingClientRect().height);
            try { localStorage.setItem(STORE, String(h)); } catch { }
            this.emit("resize", null, { height: h });
          };
          g.addEventListener("pointermove", move);
          g.addEventListener("pointerup", up, { once: true });
          g.addEventListener("pointercancel", up, { once: true });
        });
        g.addEventListener("dblclick", () => {
          this.classList.add("resetting");
          this.style.top = this.style.bottom = "";
          this.style.height = "";
          try { localStorage.removeItem(STORE); } catch { }
          setTimeout(() => { this.classList.remove("resetting"); this.refresh(); }, 260 * Pane.motion());
          this.emit("resize", null, { height: null });
        });
      });
    }
    // ---------------- 在搜索行空白处按住拖动，挪整个面板（2026-11-25）；只在这次打开期间有效，下次呼出由页面放回鼠标旁 ----------------
    // 搜索框、按钮不算空白；上边缘 8px 是改高度的拖动区（.clip-grip 盖在上面），所以能拖的是搜索框四周的留白
    initMove() {
      const head = this.querySelector(".clip-head");
      head.addEventListener("pointerdown", (e) => {
        if (e.button !== 0 || e.target.closest(".clip-search, button")) return;
        e.preventDefault();
        head.setPointerCapture(e.pointerId);
        const r = this.getBoundingClientRect(), x0 = e.clientX, y0 = e.clientY;
        let moved = false;
        const move = (ev) => {
          const dx = ev.clientX - x0, dy = ev.clientY - y0;
          if (!moved && Math.abs(dx) < 4 && Math.abs(dy) < 4) return;
          if (!moved) { moved = true; this.classList.add("moving"); this.style.right = this.style.bottom = "auto"; }
          // 照 WinUI 的 ClampPosition：夹在可见区里，四周留 8
          this.style.left = Math.round(Math.min(Math.max(8, r.left + dx), innerWidth - r.width - 8)) + "px";
          this.style.top = Math.round(Math.min(Math.max(8, r.top + dy), innerHeight - r.height - 8)) + "px";
        };
        const up = () => {
          head.removeEventListener("pointermove", move);
          this.classList.remove("moving");
          if (moved) this.emit("moved", null);
        };
        head.addEventListener("pointermove", move);
        head.addEventListener("pointerup", up, { once: true });
        head.addEventListener("pointercancel", up, { once: true });
      });
    }

    // 左右边缘：拖左边缘时右边不动，拖右边缘时左边不动；四周留 8。同 WinUI GlassPanel.ResizeWidthTo
    initWidthGrip(g) {
      const left = g.classList.contains("left");
      g.addEventListener("pointerdown", (e) => {
        if (e.button !== 0) return;
        e.preventDefault();
        g.setPointerCapture(e.pointerId);
        const r = this.getBoundingClientRect(), x0 = e.clientX;
        // 拖动期间统一按「左边 + 宽度」定位（页面是贴右排的），松手后也保持这个位置
        this.style.left = r.left + "px";
        this.style.right = "auto";
        this.classList.add("resizing");
        const move = (ev) => {
          const dx = ev.clientX - x0;
          const w = this.clampW(left ? r.width - dx : r.width + dx);
          const x = left ? r.right - w : r.left;
          this.style.width = w + "px";
          this.style.left = Math.round(Math.min(Math.max(8, x), innerWidth - w - 8)) + "px";
          this.refresh();
        };
        const up = () => {
          g.removeEventListener("pointermove", move);
          this.classList.remove("resizing");
          const w = Math.round(this.getBoundingClientRect().width);
          try { localStorage.setItem(STORE_W, String(w)); } catch { }
          this.emit("resize", null, { width: w });
        };
        g.addEventListener("pointermove", move);
        g.addEventListener("pointerup", up, { once: true });
        g.addEventListener("pointercancel", up, { once: true });
      });
      g.addEventListener("dblclick", () => {
        this.classList.add("resetting");
        this.style.left = this.style.right = "";
        this.style.width = "";
        try { localStorage.removeItem(STORE_W); } catch { }
        setTimeout(() => { this.classList.remove("resetting"); this.refresh(); }, 260 * Pane.motion());
        this.emit("resize", null, { width: null });
      });
    }

    // 最窄 320（紧凑档）；最宽到视口的 90%
    clampW(w) {
      return Math.round(Math.max(Math.min(MIN_W, innerWidth * 0.9), Math.min(w, innerWidth * 0.9)));
    }

    // 最矮 360；最高到所在屏幕可用高度的 90%（往上拉时不超出屏幕顶）
    clampH(h, bottom = null) {
      const max = Math.min(innerHeight * 0.9, bottom ?? Infinity, bottom == null ? innerHeight - this.getBoundingClientRect().top - 16 : Infinity);
      return Math.round(Math.max(MIN_H, Math.min(h, max)));
    }

    // ---------------- 按键 ----------------
    handleKey(e) {
      const m = this.mode?.kind;
      const key = e.key.length === 1 ? e.key.toLowerCase() : e.key;
      // Ctrl+Shift+P 钉住 / 取消钉住面板：哪种模式下都能按（Ctrl+P 是固定这一条，不带 Shift）
      if (key === "p" && e.ctrlKey && e.shiftKey && !e.altKey) { this.togglePinned(); e.preventDefault(); return true; }
      if (m === "edit") {
        if (key === "Escape") this.finishEdit(null);
        else if (key === "s" && e.ctrlKey) this.finishEdit("save");
        else if (key === "Enter" && e.ctrlKey) this.finishEdit("paste");
        else return false;
        e.preventDefault();
        return true;
      }
      if (m === "menu") {
        if (key === "ArrowDown") this.select(this.sel + 1);
        else if (key === "ArrowUp") this.select(this.sel - 1);
        else if (key === "Enter") this.runMenu(this.view[this.sel]);
        else if (/^[1-9]$/.test(key) && !e.ctrlKey && !e.altKey) { const r = this.view[+key - 1]; if (r) this.runMenu(r); }
        else if (key === "Escape" || (key === "k" && e.ctrlKey)) this.leaveMode();
        else if (key === "c" && e.ctrlKey && !e.shiftKey && !e.altKey) this.runMenu(this.view.find((r) => r.id === "copy"));   // 行上写着 Ctrl+C
        else return false;   // 打字：输入框 input 事件里退回列表接着搜
        e.preventDefault();
        return true;
      }
      if (m === "tags") {
        if (key === "ArrowDown") this.select(this.sel + 1);
        else if (key === "ArrowUp") this.select(this.sel - 1);
        else if (key === "Enter") this.toggleTag(this.view[this.sel]);
        else if (key === "Escape" || (key === "t" && e.ctrlKey)) this.leaveMode();
        else return false;
        e.preventDefault();
        return true;
      }
      const c = this.view[this.sel];
      if (key === "ArrowDown") this.select(this.sel + 1);
      else if (key === "ArrowUp") this.select(this.sel - 1);
      else if (key === "Enter") this.paste(c, e.shiftKey);
      else if (key === "p" && e.ctrlKey) this.togglePin(c);
      // Ctrl+C：搜索框里有选中文字时交给输入框复制文字，否则只复制选中的条目
      else if (key === "c" && e.ctrlKey && !e.shiftKey && !e.altKey) { if (this.input.selectionStart !== this.input.selectionEnd) return false; this.copy(c); }
      else if (key === "b" && e.ctrlKey) { if (this.likeJson(c)) this.emit("json", c); else if (this.canSplit(c)) this.emit("words", c); }
      else if (key === "k" && e.ctrlKey) this.openMenu();
      else if (key === "t" && e.ctrlKey) this.openTags(c);
      else if (key === "e" && e.ctrlKey) this.startEdit(c);
      else if (e.altKey && /^[1-9]$/.test(key)) {
        const hit = this.numbered[+key - 1];
        if (hit) { this.select(this.view.indexOf(hit)); this.paste(hit, false); }
      }
      else if (key === "Tab") { if (this.features.send && c && c !== MORE && !this.masked(c)) this.emit("send", c); }
      else if (key === "Escape") {
        if (this.input.value) { this.input.value = ""; this.render(); } else this.dispatchEvent(new CustomEvent("close", { bubbles: true }));
      } else return false;
      e.preventDefault();
      return true;
    }
  }
  Pane.define("pane-clipboard", PaneClipboard);
})();
