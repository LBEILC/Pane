// 超级面板 <pane-super>：选中文字（或文件）后长按鼠标侧键，出现在鼠标右下方（位置由页面放）。照 WinUI 的 Views/SuperView：
// 宽 360、内边距 12；选中文字引用（两行、左边竖线）→（选中外文且开了自动翻译）自动翻译 → 动作一排 → AI 结果卡片（小号）。
//   平时的动作：AI 预设动作 + 搜索 + 复制，取前 6 个（设置里能调）；自动翻译时换成 复制译文 / 翻译窗口 / 问 AI / 总结 / 复制原文 / 搜索；
//   选中的是文件：引用换成叠放的文件图标 + 数量和名字，动作换成 批量重命名 / 复制文件 / 复制路径 / 复制名称。
//   功能自定义：三个场景的动作由页面按设置给（WinUI SuperActionCatalog.Effective 排好的结果）：
//     sp.textActions = [{ id, name, icon, ai?, kind? }, …]   选中文字，最多 12 个：1～6 个各 56 一排；7～12 个折两排，每排 ⌈n/2⌉ 个平分 336
//     sp.fileActions = [{ id, name, icon, kind? }, …]        选中文件，最多 8 个，各 84、一排 4 个
//     show({ scene: "home", tools: ["clipboard", { id: "custom:x", name, icon, kind: "keys" }, …] })   小工具可混入快捷动作，最多 8 个
//   kind：undefined = 内置 / AI；"keys" = 发快捷键；"open" = 打开（事件 run 的 detail 带 kind，页面自己演示）
//
//   sp.aiActions = [{ id: "translate", name: "翻译", icon: "translate" }, …]    AI 预设动作（名字是用户设置里的）
//   sp.answer = (actionId, text) => "演示结果"                                  演示用：AI 动作的结果文字
//   sp.show({ text: "选中的文字" })                                             读不到选区：{ failure: "empty" | "permission" | "timeout" | "clipboard" }
//   sp.show({ text, auto: { direction: "英语 → 中文 · gpt-4o-mini", out: "译文" } })   选中外文、自动翻译
//   sp.show({ text, long: 6812 })                                              太长没有自动翻译：说明 + 翻译按钮
//   sp.show({ files: [{ name: "a.jpg", icon: "image", color: "#8a5be0", folder: false }, …] })
//   按场景变（2026-11-26，设计说明「超级面板按场景变」）：
//   sp.show({ scene: "dialog", dialog: { kind: "另存为", app: "记事本" }, folders: [{ name, path, source: "explorer" | "arke" | "recent" }, …] })   文件对话框：文件夹列表
//   sp.show({ scene: "home", apps: [{ name, icon, color }, …], tools: ["clipboard", "screenshot", "memo_open", "memo", "files", "launcher"], failure? })        其余：常用面板
//     failure 只在 permission / clipboard 时写顶上一行小字说明；没选中、程序不给读、超时（没选中时往往就是超时，分不清）都不写
//     常用应用多于 8 个时分页（设计说明「超级面板按场景变」，Issue #127）：每页 4 × 2，格子区高度固定、下面一排页码点 <pane-pager>；
//     滚轮 / 触控板 / 点页码点 / ← → 走过页边时横着滑到相邻一页（--dur-normal + --ease-smooth）；1～8 只管当前页的应用；每次呼出停在第一页。最多 32 个
//   sp.handleKey(e)：← → 选、1～9 执行（对话框和常用面板 1～8，常用面板还有 ↑ ↓；选中文字折两排时 ↑ ↓ 在两排之间走）、Enter（有结果时粘贴替换）、Ctrl+C 复制结果、Ctrl+R 重新生成、Tab 翻译窗口、Esc 关
// 事件：run（非 AI 的动作，detail: { id, text, files }；对话框里 id 为 "folder"、带 path；常用面板 id 为 "app"（带 app）或 "tool:剪贴板等"；页面做完后自己关面板）、replace（Enter 粘贴替换结果，detail.text）、
//       copy-result、translate-window（detail.text）、close。
(() => {
  "use strict";
  const FAIL = { permission: "SuperPanel_SelectionPermission", timeout: "SuperPanel_SelectionTimeout", clipboard: "SuperPanel_ClipboardUnavailable", empty: "SuperPanel_SelectionEmpty" };
  // 常用面板的内置小工具（184 起可在设置里增删排序，也可混入快捷动作；顺序由页面给）
  // 198：memo_open「打开备忘录」（只打开）和 memo「新建备忘录」分开
  const TOOLS = { clipboard: ["Common_Clipboard", "clipboard"], screenshot: ["Screenshot_Title", "scissors"], memo_open: ["Memo_OpenTitle", "note"], memo: ["SuperPanel_NewMemo", "note-new"], files: ["SuperPanel_FileSearch", "folder"], launcher: ["Common_Launcher", "search"] };
  const ROW = 336;   // 360 - 两边内边距 12
  const PER_PAGE = 8, MAX_APPS = 32;   // 常用应用：每页 4 × 2，最多 4 页（WinUI SuperPanelSettings.AppsPerPage / MaxApps）
  const cellWidth = (n) => (n <= 6 ? 56 : Math.floor(ROW / Math.ceil(n / 2)));

  // 设置列表、规则胶囊和三个场景使用相同的图标回退。编辑器只保存用户选择的图片预览。
  Pane.superActionIcon = (action, size) => action.iconPath
    ? `<pane-super-icon glyph="${Pane.esc(action.icon || "external")}" src="${Pane.esc(action.iconPath)}" size="${size}"></pane-super-icon>`
    : Pane.icon(action.icon || "external");
  class PaneSuperIcon extends HTMLElement {
    connectedCallback() {
      const size = Math.min(32, Math.max(1, Number(this.getAttribute("size")) || 19));
      this.style.cssText = `display:inline-grid;place-items:center;width:${size}px;height:${size}px`;
      this.innerHTML = Pane.icon(this.getAttribute("glyph"));
      const src = this.getAttribute("src") || "";
      if (!/^data:image\/png;base64,/i.test(src)) return;
      const image = new Image(size, size);
      image.alt = "";
      image.style.objectFit = "contain";
      image.onload = () => this.replaceChildren(image);
      image.src = src;
    }
  }
  Pane.define("pane-super-icon", PaneSuperIcon);

  class PaneSuper extends HTMLElement {
    constructor() {
      super();
      this.aiActions = [];
      this.textActions = null;   // 184：页面按设置给；没给时用默认（AI 预设 + 搜索 + 复制，前 6 个）
      this.fileActions = null;
      this.answer = () => "";
      this.items = [];
      this.selected = -1;
      this.state = {};
    }

    connectedCallback() {
      this.classList.add("glass", "panel", "super");
      if (!this.getAttribute("aria-label")) this.setAttribute("aria-label", Pane.t("Common_SuperPanel"));
      if (this.built) return;
      this.built = true;
      this.innerHTML = `
        <div class="sp-note" hidden></div>
        <div class="sp-head" hidden>${Pane.icon("folder-open")}<span></span></div>
        <div class="sp-folders" hidden></div>
        <div class="sp-home" hidden></div>
        <div class="sp-quote"></div>
        <div class="sp-files" hidden><span class="sp-stack"><i></i><i></i><i></i></span><span class="sp-ftext"><b></b><span></span></span></div>
        <div class="sp-auto" hidden>
          <div class="sp-auto-head"><span class="sp-tag">${Pane.esc(Pane.t("SuperPanel_AutoTranslate"))}</span><span class="sp-dir"></span>
            <pane-button variant="window" size="xs" icon="paste" class="sp-copy" label-key="SuperPanel_CopyTranslation"></pane-button>
            <pane-button variant="window" size="xs" icon="external" class="sp-open" label-key="SuperPanel_ContinueTranslationHint"></pane-button></div>
          <div class="sp-auto-out"></div>
        </div>
        <div class="sp-long" hidden><span></span><pane-button variant="chip" label-key="Common_Translate"></pane-button></div>
        <div class="sp-actions"></div>
        <div class="sp-result" hidden><pane-ai-card></pane-ai-card></div>`;
      this.acts = this.querySelector(".sp-actions");
      this.card = this.querySelector("pane-ai-card");
      this.list = this.querySelector(".sp-folders");
      this.home = this.querySelector(".sp-home");
      this.hl = Pane.highlight(this.acts, "sel");
      this.hlList = Pane.highlight(this.list, "sel");
      this.hlHome = Pane.highlight(this.home, "sel");
      this.box = this.acts;
      this.home.addEventListener("wheel", (e) => this.homeWheel(e), { passive: false });
      this.home.addEventListener("pick", (e) => this.flipTo(e.detail.index));
      for (const box of [this.acts, this.list, this.home]) {
        box.addEventListener("mousemove", (e) => { const el = e.target.closest("[data-i]"); if (el && +el.dataset.i !== this.selected && this.items[+el.dataset.i].enabled) this.select(+el.dataset.i); });
        box.addEventListener("click", (e) => { const el = e.target.closest("[data-i]"); if (el) this.execute(+el.dataset.i); });
      }
      this.querySelector(".sp-copy").addEventListener("click", () => this.emit("run", { id: "copy-translation", text: this.state.auto?.out }));
      this.querySelector(".sp-open").addEventListener("click", () => this.emit("translate-window", { text: this.state.text }));
      this.querySelector(".sp-long pane-button").addEventListener("click", () => this.runAi(this.aiActions.find((a) => a.id === "translate") ?? { id: "translate", name: Pane.t("Common_Translate"), icon: "translate" }));
    }

    normalActions() {
      const list = this.textActions ?? [...this.aiActions.map((a) => ({ ...a, ai: true })), { id: "search", name: Pane.t("Common_Search"), icon: "globe" }, { id: "copy", name: Pane.t("Common_Copy"), icon: "clipboard" }].slice(0, 6);
      const w = cellWidth(Math.min(list.length, 12));
      return list.slice(0, 12).map((a) => ({ ...a, width: w }));
    }
    autoActions() {
      const summary = this.aiActions.find((a) => a.id === "summary");
      return [
        { id: "copy-translation", name: Pane.t("SuperPanel_CopyTranslation"), icon: "paste" },
        { id: "translate-window", name: Pane.t("SuperPanel_TranslateWindow"), icon: "external" },
        { id: "ask", name: Pane.t("Launcher_AskAi"), icon: "ai" },
        ...(summary ? [{ ...summary, ai: true }] : []),
        { id: "copy", name: Pane.t("SuperPanel_CopyOriginal"), icon: "clipboard" },
        { id: "search", name: Pane.t("Common_Search"), icon: "globe" },
      ];
    }
    defaultFileActions() {
      return this.fileActions ?? [
        { id: "rename", name: Pane.t("Common_Rename"), icon: "pencil" },
        { id: "copy_files", name: Pane.t("Common_CopyFile"), icon: "copy" },
        { id: "copy_path", name: Pane.t("Common_CopyPath"), icon: "link" },
        { id: "copy_name", name: Pane.t("SuperPanel_CopyName"), icon: "file-name" },
      ];
    }

    show(state) {
      this.state = state;
      this.card.cancel();
      clearInterval(this.autoTimer);
      this.querySelector(".sp-result").hidden = true;
      const scene = state.scene ?? "selection";
      this.dataset.scene = scene;
      for (const [sel, on] of [[".sp-head", scene === "dialog"], [".sp-folders", scene === "dialog"], [".sp-home", scene === "home"], [".sp-actions", scene === "selection"]]) this.querySelector(sel).hidden = !on;
      const note = this.querySelector(".sp-note");
      note.hidden = !(scene === "home" && (state.failure === "permission" || state.failure === "clipboard"));
      if (!note.hidden) note.textContent = Pane.t(FAIL[state.failure]);
      this.hl.hide(); this.hlList.hide(); this.hlHome.hide();
      if (scene === "dialog") return this.showDialog(state);
      if (scene === "home") return this.showHome(state);
      this.box = this.acts;
      this.cols = 0;
      const files = state.files?.length ? state.files : null;
      this.querySelector(".sp-quote").hidden = !!files;
      this.querySelector(".sp-files").hidden = !files;
      this.querySelector(".sp-auto").hidden = !(state.auto && state.text);
      this.querySelector(".sp-long").hidden = !(state.long && state.text);
      let items;
      if (files) {
        const f = files[0], folders = files.filter((x) => x.folder).length;
        this.querySelectorAll(".sp-stack i").forEach((i, n) => { i.style.background = f.color || "var(--fill-control)"; i.innerHTML = n === 2 ? Pane.icon(f.icon || "doc") : ""; });
        this.querySelector(".sp-ftext b").textContent = files.length === 1 ? f.name
          : Pane.t(folders === 0 ? "SuperPanel_FileCount" : folders === files.length ? "SuperPanel_FolderCount" : "SuperPanel_MixedCount", files.length);
        const names = files.slice(0, 3).map((x) => x.name).join("、");
        this.querySelector(".sp-ftext span").textContent = files.length === 1 ? f.dir || "" : files.length > 3 ? Pane.t("SuperPanel_MoreNames", names) : names;
        items = this.defaultFileActions().slice(0, 8).map((a) => ({ ...a, width: 84, enabled: true }));
      } else {
        const has = !!state.text?.trim();
        const quote = this.querySelector(".sp-quote");
        quote.textContent = has ? state.text : Pane.t(FAIL[state.failure] ?? FAIL.empty);
        quote.classList.toggle("muted", !has);
        if (state.auto && has) {
          this.querySelector(".sp-dir").textContent = state.auto.direction ?? "";
          this.streamAuto(state.auto.out ?? "");
        }
        if (state.long && has) this.querySelector(".sp-long span").textContent = Pane.t("SuperPanel_AutoTranslateTooLong", state.long);
        items = (state.auto && has ? this.autoActions() : this.normalActions()).map((a) => ({ ...a, enabled: has }));
      }
      this.items = items;
      this.acts.innerHTML = items.map((a, i) => `<div class="sp-act${a.enabled ? "" : " off"}" data-i="${i}" style="width:${a.width ?? 56}px" title="${Pane.esc(a.name)}">${Pane.superActionIcon(a, 19)}<span>${Pane.esc(a.name)}</span></div>`).join("");
      this.rowSize = Math.max(1, Math.floor(ROW / (items[0]?.width ?? 56) + 0.01));
      this.acts.prepend(this.hl.el);
      this.hl.hide();
      this.selected = -1;
      if (items[0]?.enabled) requestAnimationFrame(() => this.select(0, false));   // 没读到选区时动作全是灰的，不显示选中
    }

    // 文件对话框：开着的资源管理器文件夹在前、最近用过的在后，各有小标题；最多 8 行，1～8 直接跳
    // 199：Arke 里打开的文件夹单独一组「已打开的 Arke 窗口」，和资源管理器谁最近用过谁在前（顺序由服务排好，这里照着画）
    showDialog(state) {
      for (const sel of [".sp-quote", ".sp-files", ".sp-auto", ".sp-long"]) this.querySelector(sel).hidden = true;
      const d = state.dialog ?? {};
      this.querySelector(".sp-head span").textContent = d.app ? Pane.t("Files_DialogTarget", d.kind, d.app) : Pane.t("Files_DialogTargetNoApp", d.kind);
      const folders = (state.folders ?? []).slice(0, 8);
      this.items = folders.map((x) => ({ ...x, kind: "folder", enabled: true }));
      let html = "", last = null;
      folders.forEach((x, i) => {
        if (x.source !== last) { last = x.source; html += `<div class="sp-sec">${Pane.esc(Pane.t({ explorer: "FolderJump_Explorer", arke: "FolderJump_Arke" }[x.source] ?? "FolderJump_Recent"))}</div>`; }
        html += `<div class="sp-folder" data-i="${i}">${Pane.icon("folder")}<span class="sp-ft"><b>${Pane.esc(x.name)}</b><span>${Pane.esc(x.path)}</span></span><kbd>${i + 1}</kbd></div>`;
      });
      this.list.innerHTML = html || `<div class="sp-empty">${Pane.esc(Pane.t("FolderJump_Empty"))}</div>`;
      this.list.prepend(this.hlList.el);
      this.box = this.list;
      this.cols = 1;
      this.selected = -1;
      if (this.items.length) requestAnimationFrame(() => this.select(0, false));
    }

    // 常用面板：常用应用 4 × 2（1～8 直接开）+ 一排小工具；格子之间 ← → ↑ ↓ 走。
    // 应用多于 8 个时分页：格子区固定两行高（最后一页不满也不变矮），下面一排页码点；不超过 8 个时和原来完全一样
    showHome(state) {
      for (const sel of [".sp-quote", ".sp-files", ".sp-auto", ".sp-long"]) this.querySelector(sel).hidden = true;
      const apps = (state.apps ?? []).slice(0, MAX_APPS);
      // 184：内置小工具写 Id，快捷动作写对象 { id, name, icon, kind }；最多 8 个
      const tools = (state.tools ?? Object.keys(TOOLS)).map((x) => (typeof x === "string" ? (TOOLS[x] ? { id: x, name: Pane.t(TOOLS[x][0]), icon: TOOLS[x][1] } : null) : x)).filter(Boolean).slice(0, 8);
      this.homeApps = apps;
      this.homeTools = tools;
      this.page = 0;   // 每次呼出都停在第一页：1～8 对应的总是同一批，不用先看是第几页
      this.pages = Math.max(1, Math.ceil(apps.length / PER_PAGE));
      this.wheelAcc = 0;
      const paged = this.pages > 1, first = apps.slice(0, PER_PAGE);
      const appsHtml = paged ? `<div class="sp-pages">${this.pageHtml(0)}</div><pane-pager class="sp-pager" count="${this.pages}" index="0"></pane-pager>`
        : apps.length ? apps.map((a, i) => this.tileHtml(a, i)).join("")
        : `<div class="sp-noapps"><span>${Pane.esc(Pane.t("SuperPanel_HomeSetup"))}</span><pane-button variant="chip" icon="plus" label-key="Common_Add" class="sp-addapps"></pane-button></div>`;
      // 不满一行的补空位，小工具总从新的一行开始
      const pad = !paged && apps.length % 4 ? "<i></i>".repeat(4 - (apps.length % 4)) : "";
      const toolsHtml = tools.map((t, n) => `<div class="sp-tool" data-tool="${n}" data-i="${first.length + n}">${Pane.superActionIcon(t, 19)}<span>${Pane.esc(t.name)}</span></div>`).join("");
      this.home.innerHTML = appsHtml + pad + (tools.length ? `<hr class="sp-split">${toolsHtml}` : "");
      this.home.prepend(this.hlHome.el);
      this.home.querySelector(".sp-addapps")?.addEventListener("click", () => this.emit("run", { id: "add-apps" }));
      this.box = this.home;
      this.cols = 4;
      this.setHomeItems();
      this.selected = -1;
      if (this.items.length) requestAnimationFrame(() => this.select(0, false));
    }

    tileHtml(a, i) {
      return `<div class="sp-app" data-i="${i}"><span class="sp-aic${a.color ? " colored" : ""}"${a.color ? ` style="background:linear-gradient(135deg,${a.color[0]},${a.color[1]})"` : ""}>${Pane.icon(a.icon)}</span><span class="sp-aname">${Pane.esc(a.name)}</span></div>`;
    }
    pageHtml(page) {
      return `<div class="sp-page">${this.homeApps.slice(page * PER_PAGE, (page + 1) * PER_PAGE).map((a, i) => this.tileHtml(a, i)).join("")}</div>`;
    }

    // 当前页的应用在前、小工具在后；小工具的编号跟着当前页的应用数走。分页时小工具不带数字（各页应用数不同，编号会跳）
    setHomeItems() {
      const apps = this.homeApps.slice(this.page * PER_PAGE, (this.page + 1) * PER_PAGE), tools = this.homeTools, paged = this.pages > 1;
      this.items = [...apps.map((a) => ({ kind: "app", app: a, enabled: true })), ...tools.map((t) => ({ kind: "tool", id: t.id, tool: t, enabled: true }))];
      this.appCount = apps.length;
      this.home.querySelectorAll(".sp-tool").forEach((el) => {
        const n = +el.dataset.tool, i = apps.length + n, t = tools[n];
        el.dataset.i = String(i);
        el.title = !paged && i < 8 ? Pane.t("SuperPanel_HomeNumber", t.name, i + 1) : t.name;
      });
    }

    // 翻到第 page 页：旧页往外、新页从另一边滑进来（--dur-normal + --ease-smooth，格子区裁切）；连续翻时上一段直接收尾。
    // select 给了就选中新页的那一格（← → 走过页边）；没给（滚轮、页码点）时停在同一个位置：原来选中第几格还选第几格（新页没那么多就选最后一个），选中小工具的不动
    flipTo(page, select) {
      if (this.pages < 2 || page < 0 || page >= this.pages || page === this.page) return false;
      const dir = page > this.page ? 1 : -1, oldCount = this.appCount, was = this.selected;
      const box = this.home.querySelector(".sp-pages");
      box.querySelectorAll(".sp-page.leaving").forEach((el) => el.remove());
      const old = box.querySelector(".sp-page");
      old.classList.add("leaving");
      box.insertAdjacentHTML("beforeend", this.pageHtml(page));
      const next = box.lastElementChild;
      this.page = page;
      this.setHomeItems();
      this.home.querySelector(".sp-pager").index = page;
      const to = select ?? (was < 0 ? -1 : was < oldCount ? Math.min(was, this.appCount - 1) : this.appCount + (was - oldCount));
      // 先按新页的最终位置摆好高亮，再开始滑
      if (to >= 0) this.select(Math.min(to, this.items.length - 1));
      next.style.transition = "none";
      next.style.transform = `translateX(${dir * ROW}px)`;
      next.getBoundingClientRect();
      next.style.transition = "";
      next.style.transform = "";
      old.style.transform = `translateX(${-dir * ROW}px)`;
      const done = () => old.remove();
      old.addEventListener("transitionend", done, { once: true });
      setTimeout(done, 600);
      return true;
    }

    // 滚轮：鼠标滚一格翻一页（往下 / 往右是下一页）；触控板的细小滚动攒够一段才翻，翻过一次后要等这一下滑动停住（160 ms 没有新的滚动）才能再翻，
    // 一次轻扫只翻一页、惯性不会一路翻到底。第一页往上、最后一页往下不动
    homeWheel(e) {
      if (this.pages < 2) return;
      e.preventDefault();
      const delta = Math.abs(e.deltaX) > Math.abs(e.deltaY) ? e.deltaX : e.deltaY;
      const notch = Math.abs(e.wheelDelta) >= 120 && e.wheelDelta % 120 === 0;
      if (notch) { this.flipTo(this.page + Math.sign(delta)); return; }
      clearTimeout(this.wheelQuiet);
      this.wheelQuiet = setTimeout(() => { this.wheelLocked = false; this.wheelAcc = 0; }, 160);
      if (this.wheelLocked) return;
      this.wheelAcc += delta;
      if (Math.abs(this.wheelAcc) < 40) return;
      this.flipTo(this.page + Math.sign(this.wheelAcc));
      this.wheelLocked = true;
      this.wheelAcc = 0;
    }

    // ← →：照原来的顺序一格一格走；分页时从这一页最后一个应用往右翻到下一页的第一个，从第一个往左翻到上一页的最后一个
    homeStep(dir) {
      const i = this.selected;
      if (this.pages > 1 && dir > 0 && i === this.appCount - 1 && this.page < this.pages - 1) return this.flipTo(this.page + 1, 0);
      if (this.pages > 1 && dir < 0 && i === 0 && this.page > 0) return this.flipTo(this.page - 1, PER_PAGE - 1);
      this.select(i + dir);
    }

    // ↑ ↓：常用面板在应用格子和小工具之间按列走（小工具 184 起可能两行）；对话框列表一行一行走；选中文字 / 文件折两排时在两排之间走
    moveVertical(dir) {
      if (this.cols === 1) return this.select(this.selected + dir);
      if (this.cols === 0) {
        const size = this.rowSize ?? 6, i = Math.max(0, this.selected), row = Math.floor(i / size) + dir;
        if (row < 0 || row * size >= this.items.length) return;
        const to = Math.min(row * size + (i % size), this.items.length - 1);
        if (this.items[to].enabled) this.select(to);
        return;
      }
      const apps = this.appCount, n = this.items.length, i = this.selected, tools = n - apps;
      const appRows = Math.ceil(apps / 4), toolRows = Math.ceil(tools / 4);
      const row = i < apps ? Math.floor(i / 4) : appRows + Math.floor((i - apps) / 4), col = i < apps ? i % 4 : (i - apps) % 4;
      const to = row + dir;
      if (to < 0 || to >= appRows + toolRows) return;
      this.select(to < appRows ? Math.min(to * 4 + col, apps - 1) : apps + Math.min((to - appRows) * 4 + col, tools - 1));
    }

    // 自动翻译的译文：先是半透明的「…」，再逐字出来
    streamAuto(text) {
      const out = this.querySelector(".sp-auto-out");
      const chars = [...text];
      let n = 0;
      out.textContent = "…";
      out.classList.add("waiting");
      clearInterval(this.autoTimer);
      this.autoTimer = setTimeout(() => {
        out.classList.remove("waiting");
        this.autoTimer = setInterval(() => {
          n = Math.min(chars.length, n + 2);
          out.textContent = chars.slice(0, n).join("");
          if (n >= chars.length) clearInterval(this.autoTimer);
        }, 45);
      }, 380);
    }

    select(i, animate = true) {
      if (!this.items.length) return;
      this.selected = (i + this.items.length) % this.items.length;
      const hl = this.box === this.list ? this.hlList : this.box === this.home ? this.hlHome : this.hl;
      hl.move(this.box.querySelector(`[data-i="${this.selected}"]`), animate);
    }

    execute(i) {
      const a = this.items[i];
      if (!a || !a.enabled) return;
      this.select(i);
      if (a.kind === "folder") { this.emit("run", { id: "folder", path: a.path, name: a.name }); return; }
      if (a.kind === "app") { this.emit("run", { id: "app", app: a.app }); return; }
      if (a.kind === "tool") { this.emit("run", { id: "tool:" + a.id, kind: a.tool?.kind, name: a.tool?.name }); return; }
      const text = this.state.text;
      if (a.id === "translate-window") { this.emit("translate-window", { text }); return; }
      if (a.ai) { this.runAi(a); return; }
      this.emit("run", { id: a.id, kind: a.kind, name: a.name, text: a.id === "copy-translation" ? this.state.auto?.out : text, files: this.state.files });
    }

    runAi(a) {
      this.cardAction = a.id;
      this.querySelector(".sp-result").hidden = false;
      const t = Pane.t;
      this.card.start({ title: a.name, icon: a.icon, model: this.model ?? "", compact: true,
        hints: a.id === "translate"
          ? [["Enter", t("SuperPanel_PasteReplace")], ["Ctrl+C", t("Common_Copy")], ["Tab", t("SuperPanel_TranslateWindow")], ["Esc", t("Common_Close")]]
          : [["Enter", t("SuperPanel_PasteReplaceSelection")], ["Ctrl+C", t("Common_Copy")], ["Ctrl+R", t("Common_Regenerate")], ["Esc", t("Common_Close")]] });
      this.card.stream(this.answer(a.id, this.state.text) ?? "");
    }

    handleKey(e) {
      const resultShown = !this.querySelector(".sp-result").hidden;
      const hasResult = resultShown && this.card.result;
      const k = e.key;
      const scene = this.dataset.scene;
      if ((k === "ArrowLeft" || k === "ArrowRight") && scene === "home") this.homeStep(k === "ArrowLeft" ? -1 : 1);
      else if ((k === "ArrowLeft" || k === "ArrowRight") && scene !== "dialog") { if (this.items[0]?.enabled) this.select(this.selected + (k === "ArrowLeft" ? -1 : 1)); }
      else if ((k === "ArrowUp" || k === "ArrowDown") && (scene !== "selection" || (this.items.length > (this.rowSize ?? 6) && this.items[0]?.enabled && !resultShown))) this.moveVertical(k === "ArrowUp" ? -1 : 1);
      else if (scene === "home" && /^[1-8]$/.test(k) && !e.ctrlKey) { if (this.pages < 2 || +k <= this.appCount) this.execute(+k - 1); }   // 分页时 1～8 只管当前页的应用，没有应用的空位不动
      else if (scene === "dialog" && /^[1-8]$/.test(k) && !e.ctrlKey) this.execute(+k - 1);
      else if (scene === "selection" && /^[1-9]$/.test(k) && !e.ctrlKey) this.execute(+k - 1);   // 184：1～9（10～12 用方向键）
      else if (k === "Enter" && hasResult) this.emit("replace", { text: this.card.result });
      else if (k === "Enter") this.execute(this.selected);
      else if ((k === "c" || k === "C") && e.ctrlKey && hasResult) this.emit("copy-result", { text: this.card.result });
      else if ((k === "r" || k === "R") && e.ctrlKey && resultShown) this.runAi(this.items.find((a) => a.id === this.cardAction) ?? { id: this.cardAction, name: "", icon: "ai" });
      else if (k === "Tab" && this.state.text && (this.state.auto || (resultShown && this.cardAction === "translate"))) this.emit("translate-window", { text: this.state.text });
      else if (k === "Escape") this.emit("close");
      else return false;
      e.preventDefault();
      return true;
    }

    close() { this.card?.cancel(); clearInterval(this.autoTimer); }
    emit(name, detail = {}) { this.dispatchEvent(new CustomEvent(name, { bubbles: true, detail })); }
  }
  Pane.define("pane-super", PaneSuper);
})();
