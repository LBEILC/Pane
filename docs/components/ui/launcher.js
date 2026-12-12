// 启动器 <pane-launcher>：一级面板的外框和显示，搜索规则留在页面里（WinUI 也一样：LauncherView 只显示，结果由服务给）。
// 照 WinUI 的 Views/LauncherView.xaml：宽 592（size="compact" 510、size="wide" 756）；搜索行 60；结果区最高 452、内边距 4 8 8；
// 格子 82 × 92（图标 40、名字最多两行）；列表行 48；「查看全部」行 38；底部提示栏 34。
//
//   <pane-launcher id="lx"></pane-launcher>
//   lx.show([                                      ← 一组一组给，顺序就是显示顺序
//     { kind: "calc", rows: [{ title: "42", cell: "calc", what, keys }] },
//     { kind: "tiles", label: "应用", rows: [{ title, icon, color: ["#3fa9f5", "#1769c4"], range: [0, 2], cell: "app", what, keys }] },
//     { kind: "tiles", label: "对「报价」", rows: [{ title: "翻译", icon: "translate", number: "1", cell: "action", … }] },   ← 没有 color 是中性底
//     { kind: "list", label: "文件", rows: [{ title, sub, icon, color, mono: true, hotkey: "Alt+1", cell: "file", … },
//                                          { title: "在文件窗口中查看全部 24 个", more: true, cell: "more", … }] },
//   ], { select: 0 });                            ← 不给 select 就照 WinUI 的默认选中：算式 > 首选项 > 应用 / 命令 / 附件动作 > 文件 > 第一项
//   分组可以带 key（issue 101，WinUI LauncherSection.Foldable）：组名可点击折叠 / 展开，右边一个小箭头（折叠的常显向右，展开的悬停才出、向下）；
//   folded: true = 设置里默认折叠。折叠的组只出组名和一行「展开 N 项」（cell "expand"，样式同「查看全部」，Enter 展开）。
//   这次打开期间点过的记在组件里（lx.foldReset() 清掉，呼出时调）；隐藏的组由页面自己不给。
//   每一项：title 标题；range 要加粗下划线的字（[起, 止)，按字符算）；sub 副标题；icon 图标名；color 渐变两色（没有就是中性底）；
//          preferred 首选项（按使用频率排出来的，留在自己组里排第一，没有算式时默认选中；WinUI LauncherResult.Preferred，原来的「最佳结果」）；tag 行尾类型小标签（文件的大写扩展名、「文件夹」，issue 82，WinUI LauncherRow.TypeTag）；hotkey 行尾组合键；number 动作格子的序号（按住 Alt 显示）；mono 副标题用等宽字（文件路径、终端命令）；
//          remove 网页搜索历史行：选中时行尾出 ×，点它或 Shift+Delete 发 remove 事件；
//          cell 种类 —— 决定默认选中和底栏（照 WinUI 的 LauncherCell 和 UpdateFoot）：
//            calc / app / command / settings（系统设置）/ timer / action / file / more / attachment /
//            web（网页搜索行，有 lx.engine 时底栏写「使用 X 搜索」）/ web-hint（只输入了站点关键字、还没有历史）/
//            terminal（「在终端中运行」，sub 是命令）/ completion（补全）/ terminal-hint（只输入了「>」）/
//            direct（关键字直达，action + text）；
//          action 动作格子 / 直达是哪个：translate / ask / files / web（网页搜索）/ 其他；
//          actions Ctrl+K 操作列表里的操作（见下），不给时应用、文件用默认的几项；pinned 应用已固定到首页；aliases 应用现在的搜索别名；
//          what / keys 选中时底栏的说明和按键（keys: [["Enter", "打开"], ["Ctrl+Enter", "打开所在文件夹"]]）。
//          不给 what / keys 时按 cell 自动写（文字取真实资源，用到 lx.value 当搜索词）。
//   tab-files 属性 = "false"：不加「Tab 搜索文件」兜底（WinUI 带附件、终端模式时不兜底；有附件、输入以「>」开头时组件自己也不加）。
//   lx.attachment = { icon: "clipboard", text: "…" } | null    附件胶囊；有附件时输入框提示换成「输入要对附件执行的操作」
//   lx.engine = { name: "百度", img?: "url" } | null           关键字搜网页时放大镜换成站点徽章（没有图标时写站点名首字），旁边一条细分隔线
//   lx.card = "<div class=…>…</div>" | 元素 | null             AI 结果卡片：代替结果列表，底栏收起
//   lx.notice = { kind: "ready" | "updated", version, detail } | null   最上面的提示条（<pane-notice>，事件 primary / dismiss 冒泡上来）
//   lx.value / lx.input / lx.rows / lx.selected / lx.select(i) / lx.focus() / lx.warn(i, text)（失败原因写在这一行，5 秒后消失）
//
// Ctrl+K 或右键（应用、命令、文件）：结果区就地换成这一项的操作列表（WinUI 不弹菜单）。第一行「打开」，应用和命令接着是「固定到首页 / 取消固定」「设置快捷键」，
//   命令（2026-12-09 用户定：内置能力要和应用一样能固定）没有别的操作；Pane 能力的命令（row.tray 是 true / false）多一行「在托盘菜单中显示 / 不在托盘菜单中显示」，
//   后面是 row.actions：new-window / run-as-admin / open-location / copy-file / copy-path / properties / remove-from-apps / edit-aliases / remove-from-recent / uninstall。
//   new-window「打开新窗口」：应用已有窗口时才给，排在「打开」正下方；copy-file 文件行自带，文件夹写「复制文件夹」。
// 文件行可以按住拖出（HTML 拖放演示，放下后发 dragged-out 事件，页面收起启动器）；Ctrl+C（输入框没有选中文字时）发 copy-file 事件。
//   数字键直接执行，Esc 或再按 Ctrl+K 回到结果、选回这一项；卸载要按两次。没有任何操作时底栏写「该项没有更多操作」。
//   选「设置搜索别名」：输入框换成现有别名（空格隔开），胶囊显示应用名；Enter 保存（最多 8 个、每个最多 32 字）、Esc 取消，都回到原来的结果。
//
// 事件：query（输入变了，detail.value）、run（Enter / Tab / 点击 / Alt+数字，detail: { row, index, tab, ctrl, shift }）、
//       menu-run（操作列表里执行了一项，detail: { row: 那一项, action }，可 preventDefault 拦下默认处理）、alias（detail: { row, names }）、
//       remove（历史行的 ×，detail: { row, index }）、
//       escape（可 preventDefault 拦下；默认分步退出：别名 → 操作列表 → 卡片 → 输入 → 附件 → close）、detach（去掉附件）、close。
(() => {
  "use strict";
  const WIDTH = { compact: 510, wide: 756 };
  const MAX_RESULTS = 452;
  // 操作列表每项的文字和图标（WinUI MenuLabel）
  const MENU = {
    open: ["Common_Open", "external"],
    "run-as-admin": ["Launcher_RunAsAdmin", "shield"],
    "open-location": ["Common_OpenContainingFolder", "folder"],
    "new-window": ["Launcher_NewWindow", "plus"],
    "copy-file": ["Common_CopyFile", "copy"],
    "copy-path": ["Common_CopyPath", "link"],
    properties: ["Launcher_Properties", "info"],
    "remove-from-apps": ["Launcher_RemoveFromApps", "eye-off"],
    "edit-aliases": ["Launcher_EditAliases", "hash"],
    "remove-from-recent": ["Launcher_RemoveFromRecent", "eraser"],
    uninstall: ["Launcher_Uninstall", "trash"],
    hotkey: ["Launcher_SetAppHotkey", "keyboard"],
  };
  const DEFAULT_ACTIONS = { app: ["run-as-admin", "open-location", "copy-path", "properties", "edit-aliases"], file: ["open-location", "copy-file", "copy-path", "properties"] };

  const mark = (text, range) => {
    if (!range) return Pane.esc(text);
    const c = [...text];
    return Pane.esc(c.slice(0, range[0]).join("")) + "<mark>" + Pane.esc(c.slice(range[0], range[1]).join("")) + "</mark>" + Pane.esc(c.slice(range[1]).join(""));
  };
  const iconBox = (row, cls) => row.color
    ? `<span class="${cls} colored" style="background:linear-gradient(135deg,${row.color[0]},${row.color[1]})">${Pane.icon(row.icon)}</span>`
    : `<span class="${cls}">${Pane.icon(row.icon)}</span>`;
  // 站点名首字（WinUI EngineBadgeImages.Monogram）：英文字母大写，其他取第一个字
  // 按住 Ctrl 时前 9 个结果出的序号（issue 75，WinUI LauncherRow.IsResult）：应用、命令、文件；动作格子归 Alt，算式、「查看全部」、操作菜单不算
  const isResult = (r) => !r.more && !["action", "more", "menu", "calc", "attachment"].includes(r.cell);
  const rnumHtml = (r) => r._rnum ? `<span class="lx-rnum">${r._rnum}</span>` : "";
  const monogram = (name) => { const t = [...String(name).trim()]; return !t.length ? "?" : /[a-z]/i.test(t[0]) ? t[0].toUpperCase() : t[0]; };

  class PaneLauncher extends HTMLElement {
    constructor() {
      super();
      this.sections = [];
      this.rows = [];
      this.selected = -1;
      this._attachment = null;
      this._engine = null;
      this._card = null;
      this._menu = null;    // 操作列表 { target, prev（原来的分组）}
      this._alias = null;   // 别名编辑 { target, prev, value }
      this._armed = null;   // 待确认 / 出错的那一行 { row, timer }
      this._raw = [];       // 页面给的分组（折叠前）
      this._fold = {};      // 这次打开期间点过的折叠状态 { key: true / false }
    }

    connectedCallback() {
      this.classList.add("glass", "panel", "launcher");
      if (!this.getAttribute("aria-label")) this.setAttribute("aria-label", Pane.t("Common_Launcher"));
      if (this.built) return;
      this.built = true;
      const w = WIDTH[this.getAttribute("size")];
      if (w) this.style.width = w + "px";
      this.innerHTML = `
        <pane-notice hidden></pane-notice>
        <div class="lx-search">
          <span class="lx-glyph"><span class="lx-mag">${Pane.icon("search")}</span><span class="lx-engine"></span><span class="lx-divider"></span></span>
          <span class="lx-attach" hidden></span>
          <input class="lx-input" type="text" autocomplete="off" spellcheck="false">
          <button type="button" class="lx-badge" tabindex="-1">Pane</button>
        </div>
        <div class="lx-wrap"><div class="lx-results"><div class="lx-content"></div></div></div>
        <div class="lx-foot" hidden><span class="lx-what"></span><pane-hints class="lx-keys"></pane-hints></div>`;
      this.noticeEl = this.querySelector("pane-notice");
      this.input = this.querySelector(".lx-input");
      this.wrap = this.querySelector(".lx-wrap");
      this.scroller = this.querySelector(".lx-results");
      this.content = this.querySelector(".lx-content");
      this.chip = this.querySelector(".lx-attach");
      this.engineEl = this.querySelector(".lx-engine");
      this.hl = Pane.highlight(this.content, "sel");
      this.placeholder();
      if (this.hasAttribute("value")) this.input.value = this.getAttribute("value");

      this.input.addEventListener("input", () => {
        if (this._alias) { this.foot(this.rows[this.selected]); return; }   // 编辑别名时输入框装的是别名，不搜索
        this._menu = null;   // 操作列表里打字 = 回到列表接着搜
        this.emit("query", { value: this.input.value });
      });
      this.input.addEventListener("keydown", (e) => this.onKey(e));
      this.content.addEventListener("mousemove", (e) => {
        const el = e.target.closest("[data-i]");
        if (el && +el.dataset.i !== this.selected) this.select(+el.dataset.i, { scroll: false });
      });
      this.content.addEventListener("click", (e) => {
        const fold = e.target.closest("[data-fold]");
        if (fold) { this.toggleFold(fold.dataset.fold); return; }
        const el = e.target.closest("[data-i]");
        if (!el) return;
        if (e.target.closest(".lx-x")) { this.removeAt(+el.dataset.i); return; }
        this.run(+el.dataset.i, { ctrl: e.ctrlKey, shift: e.shiftKey });
      });
      // 拖出文件：WinUI 按住移动 6 像素才开始拖、交给目标的是文件本身（CF_HDROP）；网页只演示「拖得动、放下后收起」
      this.content.addEventListener("dragstart", (e) => {
        const el = e.target.closest("[data-i]"), r = el && this.rows[+el.dataset.i];
        if (!r || r.cell !== "file") { e.preventDefault(); return; }
        e.dataTransfer.effectAllowed = "copy";
        e.dataTransfer.setData("text/plain", r.sub ? `${r.sub}\\${r.title}` : r.title);
        this.classList.add("dragging-out");
      });
      this.content.addEventListener("dragend", (e) => {
        this.classList.remove("dragging-out");
        if (e.dataTransfer.dropEffect !== "none") this.emit("dragged-out", {});
      });
      this.content.addEventListener("contextmenu", (e) => {
        const el = e.target.closest("[data-i]");
        if (!el || this._menu || this._alias || this._card) return;
        e.preventDefault();
        this.select(+el.dataset.i, { scroll: false });
        this.openMenu(+el.dataset.i);
      });
      // 右边「Pane」胶囊：点一下打开设置（宿主收起启动器）；只能点，不能拖，拖动在搜索行别的空白处
      const badge = this.querySelector(".lx-badge");
      badge.title = badge.ariaLabel = Pane.t("Launcher_OpenSettingsHint");
      badge.addEventListener("click", () => this.emit("settings"));
      this.chip.addEventListener("click", (e) => {
        if (!e.target.closest("button")) return;
        if (this._alias) { this.exitAlias(); return; }
        this.attachment = null;
        this.emit("detach");
        this.input.focus({ preventScroll: true });
      });
      // 结果区内容变高变矮（字体加载、卡片逐字出来）时跟着改外层高度
      new ResizeObserver(() => this.fit()).observe(this.content);
      // 按住 Alt：动作格子左上角出数字（WinUI ShowNumbers）
      const alt = (on) => this.classList.toggle("alt", on && !this._card);
      addEventListener("keydown", (e) => { if (e.key === "Alt") alt(true); });
      addEventListener("keyup", (e) => { if (e.key === "Alt") alt(false); });
      addEventListener("blur", () => alt(false));
      // 按住 Ctrl 稍停（350 ms）结果出序号；Ctrl+V、Ctrl+Enter 这类一按就松的组合键不出，免得闪一下（WinUI ArmResultNumbers）
      let ctrlTimer = 0;
      this.ctrlNums = (on) => { clearTimeout(ctrlTimer); this.classList.toggle("ctrl", on && !this._card); };
      addEventListener("keydown", (e) => {
        if (e.key === "Control") { if (!e.repeat) { clearTimeout(ctrlTimer); ctrlTimer = setTimeout(() => this.ctrlNums(true), 350); } }
        else clearTimeout(ctrlTimer);
      });
      addEventListener("keyup", (e) => { if (e.key === "Control") this.ctrlNums(false); });
      addEventListener("blur", () => this.ctrlNums(false));
    }

    // 最上面的提示条（新版本已下载好 / 已更新到），见 ui/notice.js；null 收起
    get notice() { return this.noticeEl?.notice ?? null; }
    set notice(n) { this.noticeEl.notice = n; }

    get value() { return this.input?.value ?? ""; }
    set value(v) { this.input.value = v; }
    focus(opts) { this.input.focus(opts); }

    get attachment() { return this._attachment; }
    set attachment(a) {
      this._attachment = a;
      if (!this._alias) this.paintChip(a);
      this.placeholder();
    }
    // 胶囊：附件，或编辑别名时的应用名（WinUI 共用 AttachChip）
    paintChip(a) {
      if (!a) { this.chip.hidden = true; this.chip.innerHTML = ""; return; }
      const tip = Pane.t("Launcher_RemoveAttachmentHint");
      this.chip.innerHTML = `${Pane.icon(a.icon || "clipboard")}<span title="${Pane.esc(a.text)}">${Pane.esc(a.text)}</span>` +
        `<button type="button" title="${Pane.esc(tip)}" aria-label="${Pane.esc(tip)}">${Pane.icon("close")}</button>`;
      this.chip.hidden = false;
      // 重新播一次弹入
      this.chip.style.animation = "none"; void this.chip.offsetWidth; this.chip.style.animation = "";
    }
    placeholder() {
      const key = this._alias ? "Launcher_AliasPlaceholder" : this._attachment ? "Launcher_AttachmentPlaceholder" : this.getAttribute("placeholder-key") || "Launcher_SearchPlaceholder";
      this.input.placeholder = this.getAttribute("placeholder") && !this._attachment && !this._alias ? this.getAttribute("placeholder") : Pane.t(key);
    }

    // 引擎徽章（issue 43）：进入时放大镜缩小淡出、徽章回弹放大淡入；换站点时徽章轻轻弹一下；退出反过来
    get engine() { return this._engine; }
    set engine(e) {
      const was = this._engine;
      if ((was && e && was.name === e.name) || (!was && !e)) return;
      this._engine = e || null;
      if (e) this.engineEl.innerHTML = e.img ? `<img src="${Pane.esc(e.img)}" alt="">` : Pane.esc(monogram(e.name));
      this.engineEl.title = e ? e.name : "";
      this.classList.toggle("web", !!e);
      if (e && was) { this.engineEl.classList.remove("pulse"); void this.engineEl.offsetWidth; this.engineEl.classList.add("pulse"); }
    }

    get card() { return this._card; }
    set card(c) {
      if (c && !this._card) this.beforeCard = this.selected;   // 进卡片前记住选中项
      this._card = c || null;
      this.classList.remove("alt");
      this.draw();
      if (!this._card && this.beforeCard >= 0) this.select(this.beforeCard, { animate: false, scroll: false });   // 退出卡片：高亮回到原来那一项
    }

    show(sections, opts = {}) {
      this.disarm(false);
      this._menu = null;
      this._raw = sections.filter((s) => s.rows && s.rows.length);
      this.sections = this.applyFold(this._raw);
      this._card = null;
      this.draw();
      this.scroller.scrollTop = 0;
      this.select(opts.select ?? this.defaultSelection(), { animate: false, scroll: false });
    }

    // ---------------- 板块折叠 ----------------
    foldReset() { this._fold = {}; }
    folded(s) { return !!s.key && (this._fold[s.key] ?? !!s.folded); }
    applyFold(sections) {
      return sections.map((s) => !this.folded(s) ? s : {
        ...s, kind: "list", _folded: true,
        rows: [{ title: Pane.t("Launcher_ExpandSection", s.rows.length), sub: s.name ?? s.label, icon: "chev-d", more: true, key: s.key, cell: "expand" }],   // sub 是底栏「展开「X」」里的名字（组名带引号的给 name）
      });
    }
    toggleFold(key) {
      if (this._menu || this._alias || this._card) return;
      const s = this._raw.find((x) => x.key === key);
      if (!s) return;
      this._fold[key] = !this.folded(s);
      this.sections = this.applyFold(this._raw);
      this.draw();
      const first = this.rows.findIndex((r) => this.sections.find((x) => x.key === key)?.rows.includes(r));
      this.select(first >= 0 ? first : this.defaultSelection(), { animate: false });
    }

    // 默认选中（WinUI DefaultSelection）：算式 > 首选项 > 应用 / 命令 / 附件动作 > 文件 > 第一项。动作行位置固定，不因为默认选中挪位置
    defaultSelection() {
      // 首选项（原来的「最佳结果」）：没有算式时默认选它；在折叠的组里时没有这一行
      const best = this.rows.findIndex((r) => r.preferred);
      if (best >= 0 && !this.rows.some((r) => r.cell === "calc")) return best;
      let i = this.rows.findIndex((r) => ["calc", "app", "command", "settings", "timer", "attachment", "web", "web-hint", "terminal", "terminal-hint", "completion", "direct", "menu"].includes(r.cell));
      if (i < 0) i = this.rows.findIndex((r) => r.cell === "file");
      if (i < 0) i = this.rows.findIndex((r) => r.cell !== "expand");
      return i < 0 ? 0 : i;
    }

    rowHtml(r, i) {
      if (r.more) return `<div class="lx-row more" data-i="${i}">${Pane.icon(r.icon || "external")}<span class="lx-t">${Pane.esc(r.title)}</span>${Pane.keysHtml(r.cell === "expand" ? "Enter" : "Tab")}</div>`;
      const sub = r.warning ?? r.sub;
      const tail = r.remove ? `<button type="button" class="lx-x" tabindex="-1" title="${Pane.esc(Pane.t("Launcher_RemoveHistory"))}" aria-label="${Pane.esc(Pane.t("Launcher_RemoveHistory"))}">${Pane.icon("close")}</button>`
        : r.tag || r.hotkey ? `<span class="lx-tail">${r.tag ? `<pane-tag kind="chip">${Pane.esc(r.tag)}</pane-tag>` : ""}${r.hotkey ? Pane.keysHtml(r.hotkey) : ""}</span>` : "<span></span>";
      return `<div class="lx-row" data-i="${i}"${r.cell === "file" ? ' draggable="true"' : ""}>${iconBox(r, "lx-ric")}${rnumHtml(r)}<span class="lx-text"><span class="lx-t">${mark(r.title, r.range)}</span>` +
        (sub ? `<span class="lx-s${r.mono && r.warning == null ? " mono" : ""}">${Pane.esc(sub)}</span>` : "") + `</span>` + tail + `</div>`;
    }

    draw() {
      this.rows = [];
      let html = "", n = 0;
      const rnum = (r) => { r._rnum = !this._card && isResult(r) && n < 9 ? ++n : 0; return rnumHtml(r); };
      if (this._card) {
        html = typeof this._card === "string" ? this._card : "";
      } else {
        for (const s of this.sections) {
          if (s.kind === "calc") {
            html += `<div class="lx-calcs">` + s.rows.map((r) => `<div class="lx-calc" data-i="${this.rows.push(r) - 1}"><b>= ${Pane.esc(r.title)}</b><span>${Pane.esc(Pane.t("Launcher_CopyResultHint"))}</span></div>`).join("") + `</div>`;
            continue;
          }
          if (s.label) html += s.key
            ? `<div class="lx-label fold${s._folded ? " folded" : ""}" data-fold="${Pane.esc(s.key)}" title="${Pane.esc(Pane.t(s._folded ? "Launcher_UnfoldHint" : "Launcher_FoldHint"))}">${Pane.esc(s.label)}${Pane.icon(s._folded ? "chev-r" : "chev-d")}</div>`
            : `<div class="lx-label">${Pane.esc(s.label)}</div>`;
          if (s.kind === "tiles") {
            html += `<div class="lx-tiles">` + s.rows.map((r) => `<div class="lx-tile" data-i="${this.rows.push(r) - 1}" title="${Pane.esc(r.title)}">` +
              (r.number ? `<span class="lx-num">${Pane.esc(r.number)}</span>` : "") + rnum(r) +
              iconBox(r, "lx-tic") + `<span class="lx-name">${mark(r.title, r.range)}</span></div>`).join("") + `</div>`;
          } else {
            html += s.rows.map((r) => { rnum(r); return this.rowHtml(r, this.rows.push(r) - 1); }).join("");
          }
        }
      }
      this.content.innerHTML = html;
      this.results = this.rows.filter((r) => r._rnum);
      this.content.prepend(this.hl.el);
      if (this._card && typeof this._card !== "string") this.content.append(this._card);
      this.classList.toggle("has-card", !!this._card);
      this.hl.hide();
      this.selected = -1;
      this.querySelector(".lx-foot").hidden = !!this._card || !this.rows.length;
      if (!this.rows.length) this.foot(null);
      this.fit();
    }

    // 只重画一行（出错 / 待确认的说明写在副标题），选中和高亮不动
    repaint(i) {
      const el = this.content.querySelector(`[data-i="${i}"]`), r = this.rows[i];
      if (!el || !r || !el.classList.contains("lx-row")) return;
      el.outerHTML = this.rowHtml(r, i);
      if (i === this.selected) this.content.querySelector(`[data-i="${i}"]`).classList.add("sel");
    }

    // 外层高度 = 结果区内容高度（最高 452），用高度过渡做展开 / 收起
    fit() {
      const has = !!this._card || this.rows.length > 0;
      this.wrap.classList.toggle("has-items", has);
      this.wrap.style.height = has ? Math.min(this.content.offsetHeight, MAX_RESULTS) + 1 + "px" : "0px";
      this.wrap.scrollTop = 0;
    }

    // 面板尺寸变了（窗口缩放、圆角调整）后重新对齐高度和高亮，不做动画
    refresh() {
      if (!this.built) return;
      this.fit();
      const el = this.content.querySelector(`[data-i="${this.selected}"]`);
      if (el) this.hl.move(el, false);
    }

    els() { return [...this.content.querySelectorAll("[data-i]")]; }
    select(i, { animate = true, scroll = true } = {}) {
      if (!this.rows.length) { this.selected = -1; this.hl.hide(); this.foot(null); return; }
      this.selected = Math.max(0, Math.min(this.rows.length - 1, i));
      const el = this.content.querySelector(`[data-i="${this.selected}"]`);
      this.els().forEach((x) => x.classList.toggle("sel", x === el));
      this.hl.move(el, animate);
      if (scroll) {
        const top = el.offsetTop, bottom = top + el.offsetHeight, sc = this.scroller;
        if (top < sc.scrollTop) sc.scrollTop = top - 8;
        else if (bottom > sc.scrollTop + sc.clientHeight) sc.scrollTop = bottom - sc.clientHeight + 8;
      }
      this.foot(this.rows[this.selected]);
    }

    // 动作格子 / 直达的说明（WinUI ActionFoot）
    actionFoot(row, q) {
      const t = Pane.t;
      return row.action === "translate" ? [t("Launcher_TranslateTarget", q), [["Enter", t("Common_Translate")], ["Tab", t("Launcher_OpenTranslate")]]]
        : row.action === "ask" ? [t("Launcher_AskTarget", q), [["Enter", t("Launcher_AskAi")], ["Tab", t("Launcher_OpenChat")]]]
        : row.action === "files" ? [t("Launcher_SearchFilesTarget", q), [["Enter", t("Launcher_OpenFiles")]]]
        : row.action === "web" ? [Pane.tName("Launcher_SearchWithQuery", row.title, q), [["Enter", t("Common_Search")]]]
        : [`${row.title}「${q}」`, [["Enter", row.title]]];
    }

    // 底栏：选中的那一项按 Enter / Tab / Ctrl+Enter 会做什么。照 WinUI LauncherView.UpdateFoot
    footFor(row) {
      const q = this.value.trim(), t = Pane.t;
      if (this._alias) return { what: t("Launcher_AliasEditing", this._alias.target.title), keys: [["Enter", t("Common_Save")], ["Esc", t("Common_Cancel")]] };
      let what, keys;
      switch (row.cell) {
        case "calc": [what, keys] = [t("Launcher_CopyTarget", row.title), [["Enter", t("Common_Copy")]]]; break;
        case "app": [what, keys] = [t("Launcher_OpenTarget", row.title), [["Enter", t("Common_Open")], ["Ctrl+Enter", t("Common_OpenContainingFolder")], ["Ctrl+K", t("Launcher_MoreActions")]]]; break;
        case "menu": [what, keys] = [t("Launcher_MenuTarget", row.title, this._menu?.target.title ?? ""), [["Enter", t("Common_Execute")], ["Esc", t("Common_Back")]]]; break;
        case "terminal-hint": [what, keys] = [t("Launcher_TerminalHelp"), []]; break;
        case "direct": [what, keys] = this.actionFoot(row, row.text ?? q); break;
        case "terminal": [what, keys] = [t("Launcher_RunInTerminal", row.sub), [["Enter", t("Common_Run")], ["Ctrl+Shift+Enter", t("Launcher_RunAsAdmin")]]]; break;
        case "completion": [what, keys] = [t("Launcher_RunTarget", row.title), [["Tab", t("Launcher_FillInput")], ["Enter", t("Common_Run")], ["Ctrl+Shift+Enter", t("Launcher_AsAdmin")]]]; break;
        case "web-hint": [what, keys] = [row.title, []]; break;
        case "web":
          // 关键字搜网页（issue 43）：底栏写用哪个站点，不重复结果行；历史行多一个 Shift+Delete 删除
          [what, keys] = this._engine
            ? [Pane.tName("Launcher_SearchUsing", this._engine.name), [["Enter", t("Common_Search")], ["Tab", t("Launcher_FillInput")], ...(row.remove ? [["Shift+Delete", t("Common_Delete")]] : [])]]
            : [row.hotkey ? row.title : t("Launcher_SearchTarget", row.title), [["Enter", t("Common_Search")], ["Tab", t("Launcher_FillInput")]]];
          break;
        case "timer": [what, keys] = [row.title.replace(/…$/, ""), [["Enter", row.timer === "panel" ? t("Common_Open") : row.timer === "cancel" ? t("Common_Execute") : t("Timer_Go")]]]; break;
        case "settings": [what, keys] = [t("Launcher_OpenTarget", row.title), [["Enter", t("Common_Open")]]]; break;
        case "file": [what, keys] = [t("Launcher_OpenTarget", row.title), [["Enter", t("Common_Open")], ["Tab", t("Launcher_ViewInFiles")], ["Ctrl+K", t("Launcher_MoreActions")]]]; break;
        case "more": [what, keys] = [t("Launcher_SearchInFiles", q), [["Enter", t("Launcher_OpenFiles")]]]; break;
        case "expand": [what, keys] = [t("Launcher_ExpandTarget", row.sub), [["Enter", t("Launcher_Expand")]]]; break;
        case "action": [what, keys] = this.actionFoot(row, q); break;
        default: [what, keys] = [row.title, [["Enter", t("Common_Execute")]]];
      }
      // Tab 兜底进文件窗口：放得下（不到三个）时给算式、命令、动作加「Tab 搜索文件」；带附件、终端模式或 tab-files="false" 时不加
      const fallback = !this._attachment && !q.startsWith(">") && this.getAttribute("tab-files") !== "false";
      if (fallback && keys.length < 3 && !keys.some(([k]) => k === "Tab") && ["calc", "command", "settings", "web", "web-hint", "action"].includes(row.cell) && row.action !== "files")
        keys = [...keys, ["Tab", t("Launcher_SearchFiles")]];
      return { what, keys };
    }
    foot(row) {
      const f = row ? { ...this.footFor(row), ...(row.what != null && !this._alias ? { what: row.what } : {}), ...(row.keys && !this._alias ? { keys: row.keys } : {}) } : null;
      if (row && this._armed?.row === row) f.what = row.warning;   // 待确认 / 出错：格子没有副标题，原因写在提示栏
      this.footText(f?.what ?? "");
      this.querySelector(".lx-keys").innerHTML = (f?.keys ?? []).map(([k, label]) => `<pane-hint keys="${Pane.esc(k)}">${Pane.esc(label)}</pane-hint>`).join("");
    }
    footText(text) { this.querySelector(".lx-what").textContent = text; }

    // 失败原因 / 「再按一次确认」写在这一行（WinUI SetWarning），过一会儿自己消失
    warn(i, text, ms = 5000) {
      this.disarm(false);
      const row = this.rows[i];
      if (!row) return;
      row.warning = text;
      this._armed = { row, timer: setTimeout(() => this.disarm(), ms) };
      this.repaint(i);
      if (i === this.selected) this.footText(text);
    }
    disarm(paint = true) {
      if (!this._armed) return;
      const { row, timer } = this._armed;
      clearTimeout(timer);
      delete row.warning;
      this._armed = null;
      const i = this.rows.indexOf(row);
      if (paint && i >= 0) { this.repaint(i); if (i === this.selected) this.foot(row); }
    }

    // 方向键：左右在同一行格子里走，到头绕回这一行的另一头（issue 6）；上下走到上一行 / 下一行里横向最近的那个（格子和列表混排也成立）
    move(dir) {
      const els = this.els(), cur = els[this.selected];
      if (!cur) return;
      const top = (el) => Math.round(el.getBoundingClientRect().top);
      if (dir === "left" || dir === "right") {
        const line = els.filter((el) => el.classList.contains("lx-tile") && top(el) === top(cur));
        const at = line.indexOf(cur);
        if (line.length > 1 && at >= 0) this.select(+line[(at + (dir === "right" ? 1 : -1) + line.length) % line.length].dataset.i);
        return;
      }
      const lines = [...new Set(els.map(top))].sort((a, b) => a - b);
      const li = lines.indexOf(top(cur)) + (dir === "down" ? 1 : -1);
      if (li < 0 || li >= lines.length) return;
      const r0 = cur.getBoundingClientRect(), cx = r0.left + r0.width / 2;
      let best = null, bd = Infinity;
      for (const el of els) {
        if (top(el) !== lines[li]) continue;
        const r = el.getBoundingClientRect(), d = Math.abs(r.left + r.width / 2 - cx);
        if (d < bd) { bd = d; best = el; }
      }
      if (best) this.select(+best.dataset.i);
    }

    run(i, { tab = false, ctrl = false, shift = false } = {}) {
      const row = this.rows[i];
      if (!row) return;
      if (this._alias) { this.saveAlias(); return; }
      if (this._menu) { this.runMenu(row); return; }
      if (row.cell === "expand") { if (!tab) this.toggleFold(row.key); return; }
      this.emit("run", { row, index: i, tab, ctrl, shift });
    }

    removeAt(i) {
      const row = this.rows[i];
      if (row?.remove) this.emit("remove", { row, index: i });
    }

    // ---------------- 操作列表（050，issue 10）：就地换成这一项的操作 ----------------
    openMenu(i) {
      const target = this.rows[i];
      if (!target || this._card || this._alias || this._menu || !["app", "command", "file"].includes(target.cell)) return;
      const pinnable = target.cell === "app" || target.cell === "command";
      const actions = target.actions ?? DEFAULT_ACTIONS[target.cell] ?? [];
      const tray = target.cell === "command" && typeof target.tray === "boolean";
      if (!actions.length && !pinnable) { if (i === this.selected) this.footText(Pane.t("Launcher_NoMoreActions")); return; }
      this.disarm(false);
      const ids = ["open", ...(actions.includes("new-window") ? ["new-window"] : []), ...(pinnable ? ["pin", "hotkey"] : []), ...(tray ? ["tray"] : []), ...actions.filter((a) => a !== "new-window")];
      const rows = ids.map((id, n) => {
        const [key, icon] = id === "pin" ? (target.pinned ? ["Launcher_UnpinFromHome", "pin-off"] : ["Launcher_PinToHome", "pin"])
          : id === "tray" ? (target.tray ? ["Launcher_HideFromTray", "eye-off"] : ["Launcher_ShowInTray", "eye"])
          : id === "copy-file" && target.folder ? ["Common_CopyFolder", "copy"] : MENU[id];
        return { title: Pane.t(key), icon, hotkey: n < 9 ? String(n + 1) : null, cell: "menu", menu: id };
      });
      this._menu = { target, prev: this.sections };
      this.sections = [{ kind: "list", label: target.title, rows }];
      this.draw();
      this.scroller.scrollTop = 0;
      this.select(0, { animate: false, scroll: false });
    }
    // 回到结果、选回这一项；message 是提示栏临时说的一句
    closeMenu(message) {
      if (!this._menu) return;
      const { target, prev } = this._menu;
      this._menu = null;
      this.disarm(false);
      this.sections = prev;
      this.draw();
      this.select(Math.max(0, this.rows.indexOf(target)), { animate: false });
      if (message) this.footText(message);
    }
    runMenu(row) {
      const { target } = this._menu;
      const action = row.menu;
      const i = this.rows.indexOf(row);
      if (action === "edit-aliases") { this.enterAlias(target); return; }
      if (action === "uninstall" && this._armed?.row !== row) { this.warn(i, Pane.t("Launcher_ConfirmAction", row.title), 3000); return; }
      this.disarm(false);
      if (!this.emit("menu-run", { row: target, action }, true)) return;
      if (action === "pin") {
        target.pinned = !target.pinned;
        this.closeMenu(Pane.t(target.pinned ? "Launcher_PinnedToHome" : "Launcher_UnpinnedFromHome"));
      } else if (action === "tray") {
        target.tray = !target.tray;
        this.closeMenu(Pane.t(target.tray ? "Launcher_ShownInTray" : "Launcher_HiddenFromTray"));
      } else if (action === "remove-from-apps" || action === "remove-from-recent") {
        // 不收起启动器：回到结果重新搜，这一项就不在了
        this._menu = null;
        this.emit("query", { value: this.input.value });
      } else this.emit("close");
    }

    // ---------------- 搜索别名（078 / issue 33） ----------------
    enterAlias(target) {
      this._alias = { target, prev: this._menu?.prev ?? this.sections, value: this.input.value };
      this._menu = null;
      this.disarm(false);
      this.paintChip({ icon: "hash", text: target.title });
      this.placeholder();
      this.sections = [{ kind: "tiles", label: Pane.t("Launcher_Group_Applications"), rows: [target] }];
      this.draw();
      this.input.value = (target.aliases ?? []).join(" ");
      this.select(0, { animate: false, scroll: false });
      this.input.select();
      this.input.focus({ preventScroll: true });
    }
    saveAlias() {
      const { target } = this._alias;
      const seen = new Set();
      const names = this.input.value.split(/\s+/).filter((n) => n && !seen.has(n.toLowerCase()) && seen.add(n.toLowerCase()));
      if (names.length > 8) { this.footText(Pane.t("Launcher_AliasTooMany")); return; }
      if (names.some((n) => [...n].length > 32)) { this.footText(Pane.t("Launcher_AliasTooLong")); return; }
      target.aliases = names;
      this.emit("alias", { row: target, names });
      this.exitAlias(Pane.t(names.length ? "Launcher_AliasSaved" : "Launcher_AliasCleared", target.title));
    }
    exitAlias(message) {
      if (!this._alias) return;
      const { target, prev, value } = this._alias;
      this._alias = null;
      this.paintChip(this._attachment);
      this.placeholder();
      this.input.value = value;
      this.input.setSelectionRange(value.length, value.length);
      this.sections = prev;
      this.draw();
      this.select(Math.max(0, this.rows.indexOf(target)), { animate: false });
      if (message) this.footText(message);
    }

    onKey(e) {
      const k = e.key;
      const cur = this.els()[this.selected];
      const ctrlK = e.ctrlKey && (k === "k" || k === "K");
      // Ctrl+C：输入框没有选中文字、选中的是文件行时复制文件
      const row = this.rows[this.selected];
      if (!this._alias && !this._menu && e.ctrlKey && !e.shiftKey && (k === "c" || k === "C") && row?.cell === "file" && this.input.selectionStart === this.input.selectionEnd) {
        e.preventDefault();
        this.emit("copy-file", { row });
        return;
      }
      if (this._alias) {
        if (k === "Enter") this.saveAlias();
        else if (k === "Escape") { e.stopPropagation(); this.exitAlias(); }
        else if (!["ArrowUp", "ArrowDown", "Tab"].includes(k)) return;   // 其他键照常打字
        e.preventDefault();
        return;
      }
      if (this._menu) {
        if (/^[1-9]$/.test(k) && +k <= this.rows.length) { this.select(+k - 1); this.runMenu(this.rows[+k - 1]); }
        else if (k === "Escape" || ctrlK) { e.stopPropagation(); this.closeMenu(); }
        else if (k === "ArrowDown" || k === "ArrowUp") this.move(k === "ArrowDown" ? "down" : "up");
        else if (k === "Enter") this.runMenu(this.rows[this.selected]);
        else if (!["Tab", "ArrowLeft", "ArrowRight"].includes(k)) return;
        e.preventDefault();
        return;
      }
      if (ctrlK && !this._card) { e.preventDefault(); this.openMenu(this.selected); }
      else if (k === "ArrowDown" || k === "ArrowUp") { if (this._card) return; e.preventDefault(); this.move(k === "ArrowDown" ? "down" : "up"); }
      else if ((k === "ArrowLeft" || k === "ArrowRight") && cur && cur.classList.contains("lx-tile") && !this._card) { e.preventDefault(); this.move(k === "ArrowLeft" ? "left" : "right"); }
      else if (k === "Enter" && !this._card && this.selected >= 0) { e.preventDefault(); this.run(this.selected, { ctrl: e.ctrlKey, shift: e.shiftKey }); }
      else if (k === "Tab" && !this._card && this.selected >= 0) { e.preventDefault(); this.run(this.selected, { tab: true }); }
      else if (k === "Delete" && e.shiftKey && this.rows[this.selected]?.remove && !this._card) { e.preventDefault(); this.removeAt(this.selected); }   // 网页搜索历史行：Shift+Delete 删掉这条
      else if (e.ctrlKey && !e.shiftKey && !e.altKey && /^Digit[1-9]$/.test(e.code) && !this._card) {   // Ctrl+数字：打开第 N 个结果（issue 75）
        e.preventDefault();
        const r = this.results?.[+e.code.slice(5) - 1];
        if (r) { const i = this.rows.indexOf(r); this.ctrlNums(false); this.select(i); this.run(i); }
      }
      else if (e.altKey && /^[1-9]$/.test(k) && !this._card) {
        // 动作行折叠着：Alt+数字照样触发，先展开
        const acts = this._raw.find((s) => s.key === "actions");
        if (acts && this.folded(acts) && !this.rows.some((r) => r.number === k) && acts.rows.some((r) => r.number === k)) this.toggleFold("actions");
        const i = this.rows.findIndex((r) => r.number === k);
        if (i >= 0) { e.preventDefault(); this.select(i); this.run(i); }
      } else if (k === "Escape") {
        e.preventDefault();
        e.stopPropagation();   // Esc 由启动器自己分步处理，不再往外传（页面上的「Esc 关面板」不要跟着触发）
        if (!this.emit("escape", {}, true)) return;
        if (this._card) this.card = null;
        else if (this.input.value) { this.input.value = ""; this.emit("query", { value: "" }); }
        else if (this._attachment) { this.attachment = null; this.emit("detach"); }
        else this.emit("close");
      }
    }

    emit(name, detail = {}, cancelable = false) {
      return this.dispatchEvent(new CustomEvent(name, { bubbles: true, cancelable, detail }));
    }
  }
  Pane.define("pane-launcher", PaneLauncher);
})();
