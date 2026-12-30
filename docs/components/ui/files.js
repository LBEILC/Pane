// 文件窗口 <pane-files>（二级窗口）：启动器「查看全部」/ 搜文件、对话框搜索「查看全部」都打开它。WinUI：Views/FilesView。
// 2026-11-25 从 launcher.html 抽出来（任务 125 起对话框搜索也要用）。规则见设计说明「启动器排法与二级窗口」→「文件窗口」。
//
//   <pane-files id="fw" hidden></pane-files>
//   fw.files = [{ name, path（所在文件夹）, type: "folder" | "doc" | "sheet" | …, size, mod（显示用）, days（几天前改的）, thumb?, lines? }]
//   fw.remembered = (q, f) => bool       这个输入以前选过 f（搜索记忆），按相关度时排最前
//   fw.near = "D:\\图片"                  当前目录，里面的结果靠前（issue 126）
//   fw.open(q, { focus, dialog })        focus：要选中的那一项；dialog：为对话框选（见下），不给就是普通模式
//     dialog = { save: bool, app: "画图", filterName: "图像文件" | null, exts: ["png", …] | null, foldersOnly: bool, openOnEnter: bool }
//   事件：pick（为对话框选时 Enter / 双击 / 预览里的按钮，detail: { file, how: "enter" | "shift" | "ctrl" }，页面让对话框跳过去、窗口随后关掉）、
//         toast（detail: 文字，普通模式下打开、复制这些演示提示）、exit-dialog（点了目标标签的 ×）、close。
//
// 为对话框选（任务 125）：头部种类右边加目标标签「「打开」对话框 · 画图」（× 退出这个模式）和筛选小标签；按键同对话框搜索条：
//   文件夹 Enter 跳转；「打开」里的文件 Enter 打开、Shift+Enter 仅填入文件名（openOnEnter 为 false 时对调）；
//   「另存为」里的文件 Enter 保存到此处、Ctrl+Enter 使用此文件名。「选择文件夹」对话框（foldersOnly）只列文件夹，别的分类变灰。
//   对话框限定了文件类型时文件只给这些扩展名（文件夹照常），左边数量也按筛选后的算。
(() => {
  "use strict";
  const TYPES = {
    folder: { key: "Files_CategoryFolder", icon: "folder", color: "#e0a82e" },
    doc: { key: "Files_CategoryDocument", icon: "doc", color: "#2b6cd4" },
    sheet: { key: "Files_CategorySpreadsheet", icon: "doc", color: "#1f8a4c" },
    slide: { key: "Files_CategoryPresentation", icon: "doc", color: "#d0602a" },
    pdf: { name: "PDF", icon: "doc", color: "#d64545" },
    text: { key: "Files_CategoryText", name: "文本", icon: "text", color: "#6b7385" },
    image: { key: "Files_CategoryImage", name: "图片", icon: "image", color: "#8a5be0" },
    video: { key: "Files_CategoryVideo", icon: "video", color: "#d0447c" },
    audio: { key: "Files_CategoryAudio", icon: "music", color: "#1fa3a3" },
    zip: { key: "Files_CategoryArchive", icon: "app", color: "#8d6e4f" },
    exe: { key: "Files_CategoryProgram", icon: "app", color: "#4a5263" },
  };
  const typeName = (id) => (TYPES[id].key && Pane.t(TYPES[id].key) !== TYPES[id].key ? Pane.t(TYPES[id].key) : TYPES[id].name);
  const CATS = ["all", "folder", "doc", "sheet", "slide", "pdf", "text", "image", "video", "audio", "zip", "exe"];
  const catName = (id) => (id === "all" ? "全部" : typeName(id));
  // 行尾类型标签（issue 60 / 82）：文件是大写扩展名（最多 8 个字母），文件夹是「文件夹」。WinUI FileKinds.TypeTag
  const typeTag = (f) => (f.type === "folder" ? typeName("folder") : /\.([^.\\]{1,8})$/.exec(f.name)?.[1].toUpperCase() ?? null);
  const ext = (f) => (/\.([^.\\]+)$/.exec(f.name)?.[1] ?? "").toLowerCase();
  const esc = (s) => Pane.esc(s);
  const ficon = (t) => `<span class="ficon" style="background:${TYPES[t].color}">${Pane.icon(TYPES[t].icon)}</span>`;
  const matches = (f, q) => q.toLowerCase().split(/\s+/).filter(Boolean).every((t) => f.name.toLowerCase().includes(t));
  // 命中那一处加粗下划线：相关度算出的位置（词首命中时不是第一处）
  const hl = (f, q) => {
    q = q.trim();
    const at = f.rank && f.rank.at >= 0 && !/\s/.test(q) ? f.rank.at : f.name.toLowerCase().indexOf(q.toLowerCase());
    return !q || at < 0 ? esc(f.name) : esc(f.name.slice(0, at)) + "<mark>" + esc(f.name.slice(at, at + q.length)) + "</mark>" + esc(f.name.slice(at + q.length));
  };

  class PaneFiles extends HTMLElement {
    files = [];
    remembered = () => false;
    near = null;
    cat = "all"; sel = 0; shown = []; byTime = false; dialog = null;

    connectedCallback() {
      this.classList.add("w2", "glass");
      Pane.whenParsed(() => this.init());
    }

    init() {
      if (this.built) return;
      this.built = true;
      this.setAttribute("aria-label", Pane.t("Common_Files"));
      this.innerHTML = `
        <div class="w2-head">
          <span class="w2-kind">${Pane.icon("folder")}${esc(Pane.t("Common_Files"))}</span>
          <span class="fw-target" hidden>${Pane.icon("link")}<span></span><button class="wbtn xs" title="${esc(Pane.t("Files_ExitDialog"))}">${Pane.icon("close")}</button></span>
          <pane-tag kind="chip" data-fw="filter" hidden></pane-tag>
          <input type="text" autocomplete="off" spellcheck="false" placeholder="${esc(Pane.t("Files_SearchPlaceholder"))}">
          <button class="wbtn fw-pin" title="总在最前">${Pane.icon("pin")}</button>
          <button class="wbtn close fw-close" title="关闭（Ctrl+W）">${Pane.icon("close")}</button>
        </div>
        <div class="w2-body">
          <nav class="rail"></nav>
          <div class="flist pane-scroll"></div>
          <aside class="preview"></aside>
        </div>
        <div class="w2-foot">
          <button class="link fw-sort">${Pane.icon("sliders")}<span></span></button>
          <label>${esc(Pane.t("Files_Preview"))}<button class="switch" role="switch" aria-checked="true"></button></label>
          <span class="grow"></span>
          <pane-hints class="fw-hints"></pane-hints>
          <span class="fw-count"></span>
        </div>`;
      const $ = (s) => this.querySelector(s);
      this.input = $(".w2-head input");
      this.input.addEventListener("input", () => { this.sel = 0; this.render(); });
      this.addEventListener("pointerdown", () => this.dispatchEvent(new CustomEvent("front")));
      this.addEventListener("keydown", (e) => this.key(e));
      $(".fw-close").addEventListener("click", () => this.close());
      $(".fw-target .wbtn").addEventListener("click", () => { this.setDialog(null); this.render(); this.dispatchEvent(new CustomEvent("exit-dialog")); this.input.focus(); });
      $(".fw-pin").addEventListener("click", (e) => { e.currentTarget.classList.toggle("on"); this.toast(e.currentTarget.classList.contains("on") ? "总在最前：开" : "总在最前：关"); });
      $(".w2-foot .switch").addEventListener("click", (e) => { const on = e.currentTarget.getAttribute("aria-checked") !== "true"; e.currentTarget.setAttribute("aria-checked", on); $(".w2-body").classList.toggle("no-preview", !on); });
      $(".fw-sort").addEventListener("click", () => { if (this.recent) return; this.byTime = !this.byTime; this.render(); });
    }

    toast(text) { this.dispatchEvent(new CustomEvent("toast", { detail: text })); }
    close() { this.hidden = true; this.dispatchEvent(new CustomEvent("close")); }

    open(q, { focus, dialog } = {}) {
      this.init();
      this.hidden = false;
      this.input.value = q || "";
      this.setDialog(dialog ?? null);
      this.cat = this.dialog?.foldersOnly ? "folder" : "all";
      this.sel = 0;
      this.render();
      if (focus) { this.sel = Math.max(0, this.shown.indexOf(focus)); this.draw(); }
      this.input.focus();
    }

    setDialog(d) {
      this.dialog = d;
      const target = this.querySelector(".fw-target"), filter = this.querySelector("[data-fw=filter]");
      target.hidden = !d;
      if (d) target.querySelector("span").textContent = Pane.t("Files_DialogTarget", d.save ? "另存为" : d.foldersOnly ? "选择文件夹" : "打开", d.app);
      filter.hidden = !d?.exts?.length;
      if (d?.exts?.length) filter.textContent = Pane.t("DialogSearch_FilterChip", d.filterName ?? d.exts.join("、"));
    }

    // 为对话框选时，文件按对话框的类型筛选；「选择文件夹」只要文件夹
    passes(f) {
      const d = this.dialog;
      if (!d || f.type === "folder") return true;
      if (d.foldersOnly) return false;
      return !d.exts?.length || d.exts.includes(ext(f));
    }

    // 未输入、不是为对话框选时列最近打开过的文件（WinUI IFileSearch.RecentAsync）：按打开时间排，排序按钮写「按打开时间」、不能点。
    // 演示拿假数据里最近改过的当「最近打开」
    get recent() { return !this.input.value.trim() && !this.dialog; }

    render() {
      const q = this.input.value.trim();
      const all = q ? this.files.filter((f) => matches(f, q) && this.passes(f))
        : this.recent ? [...this.files].sort((a, b) => (a.days ?? 999) - (b.days ?? 999)).slice(0, 12) : [];
      const rail = this.querySelector(".rail");
      rail.innerHTML = CATS.map((id) => {
        const n = id === "all" ? all.length : all.filter((f) => f.type === id).length;
        const off = this.dialog?.foldersOnly && id !== "folder";
        return `<button data-cat="${id}" aria-pressed="${this.cat === id}"${off ? " disabled" : ""}>${esc(catName(id))}<span>${n || ""}</span></button>`;
      }).join("");
      rail.querySelectorAll("button").forEach((b) => b.addEventListener("click", () => { this.cat = b.dataset.cat; this.sel = 0; this.render(); this.input.focus(); }));
      const inCat = all.filter((f) => this.cat === "all" || f.type === this.cat);
      this.shown = this.recent ? inCat : this.byTime ? [...inCat].sort((a, b) => (a.days ?? 999) - (b.days ?? 999)) : Pane.rankFiles(inCat, q, (f) => this.remembered(q, f), { near: this.near });
      this.querySelector(".fw-sort span").textContent = Pane.t(this.recent ? "Files_SortOpened" : this.byTime ? "Files_SortModified" : "Files_SortRelevance");
      this.querySelector(".fw-sort").disabled = this.recent;
      this.sel = Math.min(this.sel, Math.max(0, this.shown.length - 1));
      this.draw();
    }

    draw() {
      const q = this.input.value.trim(), list = this.querySelector(".flist");
      list.innerHTML = this.shown.length
        ? this.shown.map((f, i) => `<div class="frow${i === this.sel ? " sel" : ""}" data-i="${i}">${ficon(f.type)}<div style="min-width:0"><div class="t">${hl(f, q)}</div><div class="s">${esc(f.path)}</div></div><div class="fmeta"><div class="m${/^今天/.test(f.mod) ? " today" : ""}">${esc(f.mod)}${f.type === "folder" ? "" : `<br>${esc(f.size)}`}</div>${typeTag(f) ? `<pane-tag kind="chip">${esc(typeTag(f))}</pane-tag>` : ""}</div></div>`).join("")
        : `<div class="fempty">${esc(q ? Pane.t("Files_NotFound", q) : this.recent ? Pane.t("Files_RecentEmpty") : Pane.t("Files_SearchHint"))}</div>`;
      list.querySelectorAll(".frow").forEach((r) => {
        r.addEventListener("click", () => { this.sel = +r.dataset.i; this.draw(); });
        r.addEventListener("dblclick", () => { this.sel = +r.dataset.i; this.run("enter"); });
      });
      list.querySelector(".sel")?.scrollIntoView({ block: "nearest" });
      this.querySelector(".fw-count").textContent = this.shown.length ? Pane.t(this.recent ? "Files_RecentCount" : "Files_Count", this.shown.length) : "";
      this.hints();
      this.preview();
    }

    // 选中项的动作：普通模式 Enter 打开、Ctrl+Enter 打开所在文件夹；为对话框选时照对话框搜索条
    actions(f) {
      const d = this.dialog;
      if (!d) return [["Enter", "Common_Open", "enter"], ["Ctrl+Enter", "Common_OpenContainingFolder", "ctrl"]];
      if (!f) return [];
      if (f.type === "folder") return [["Enter", "DialogSearch_Jump", "enter"]];
      if (d.save) return [["Enter", "DialogSearch_SaveHere", "enter"], ["Ctrl+Enter", "DialogSearch_UseName", "ctrl"]];
      return d.openOnEnter !== false
        ? [["Enter", "DialogSearch_OpenNow", "enter"], ["Shift+Enter", "DialogSearch_FillName", "shift"]]
        : [["Enter", "DialogSearch_FillName", "enter"], ["Shift+Enter", "DialogSearch_OpenNow", "shift"]];
    }

    hints() {
      const q = this.input.value.trim();
      const keys = [...this.actions(this.shown[this.sel]).map(([k, l]) => [k, l]), ["Esc", q ? "Common_Clear" : "Common_Close"]];
      this.querySelector(".fw-hints").innerHTML = keys.map(([k, l]) => `<pane-hint keys="${k}" label-key="${l}"></pane-hint>`).join("");
    }

    preview() {
      const f = this.shown[this.sel], pv = this.querySelector(".preview");
      if (!f) { pv.innerHTML = ""; return; }
      const thumb = f.thumb ? `<div class="pv-thumb" style="background:${f.thumb}"></div>` : f.lines ? `<div class="pv-text">${esc(f.lines)}</div>` : `<div class="pv-thumb">${ficon(f.type)}</div>`;
      // 预览里的按钮跟着模式：为对话框选时是这一项的对话框动作 + 复制路径
      const acts = this.dialog
        ? this.actions(f).map(([, l, how]) => `<button class="chipbtn" data-how="${how}">${esc(Pane.t(l))}</button>`).join("")
        : `<button class="chipbtn" data-how="enter">${esc(Pane.t("Common_Open"))}</button><button class="chipbtn" data-how="ctrl">${esc(Pane.t("Files_ContainingFolder"))}</button>`;
      // 两行：上面打开类，下面「复制文件 / 复制文件夹」「复制路径」；复制成功后按钮文字短暂换成「已复制」（宽度不变）
      const copyFile = f.type === "folder" ? "Common_CopyFolder" : "Common_CopyFile";
      pv.innerHTML = `${thumb}<div class="pv-name">${esc(f.name)}</div>
        <div class="pv-meta"><span>${esc(Pane.t("Files_MetaType"))}</span><b>${esc(typeName(f.type))}</b><span>${esc(Pane.t("Files_MetaSize"))}</span><b>${esc(f.size)}</b><span>${esc(Pane.t("Files_MetaModified"))}</span><b>${esc(f.mod)}</b><span>${esc(Pane.t("Files_MetaLocation"))}</span><b>${esc(f.path)}</b></div>
        <div class="pv-acts"><div>${acts}</div><div><button class="chipbtn" data-how="copy-file" data-label="${copyFile}">${esc(Pane.t(copyFile))}</button><button class="chipbtn" data-how="copy" data-label="Common_CopyPath">${esc(Pane.t("Common_CopyPath"))}</button></div></div>`;
      pv.querySelectorAll("[data-how]").forEach((b) => b.addEventListener("click", () => (b.dataset.how.startsWith("copy") ? this.copied(b) : this.run(b.dataset.how))));
    }

    // 复制成功：按钮文字换成「已复制」1.5 秒，宽度锁住不跳
    copied(b) {
      b.style.minWidth = b.offsetWidth + "px";
      b.textContent = Pane.t("Common_Copied");
      clearTimeout(b._t);
      b._t = setTimeout(() => { b.textContent = Pane.t(b.dataset.label); b.style.minWidth = ""; }, 1500);
    }

    run(how) {
      const f = this.shown[this.sel];
      if (!f) return;
      if (this.dialog) {
        if (!this.actions(f).some((a) => a[2] === how)) return;
        this.dispatchEvent(new CustomEvent("pick", { detail: { file: f, how } }));
        return;
      }
      this.toast(how === "ctrl" ? `打开 ${f.path}，选中 ${f.name}` : `打开 ${f.name}`);
    }

    key(e) {
      const k = e.key;
      if (k === "ArrowDown" || k === "ArrowUp") { e.preventDefault(); this.sel = Math.max(0, Math.min(this.shown.length - 1, this.sel + (k === "ArrowDown" ? 1 : -1))); this.draw(); }
      else if (k === "Enter") { e.preventDefault(); this.run(e.ctrlKey ? "ctrl" : e.shiftKey ? "shift" : "enter"); }
      else if (k === "Escape") { e.preventDefault(); if (this.input.value) { this.input.value = ""; this.render(); } else this.toast("Esc 不会关窗口：点右上角关闭，或按 Ctrl+W"); this.input.focus(); }
      else if ((k === "w" || k === "W") && e.ctrlKey) { e.preventDefault(); this.close(); }
      // Ctrl+C（输入框没有选中文字时）复制文件
      else if ((k === "c" || k === "C") && e.ctrlKey && !e.shiftKey && this.input.selectionStart === this.input.selectionEnd && this.shown[this.sel]) {
        e.preventDefault();
        const b = this.querySelector("[data-how=copy-file]");
        if (b) this.copied(b);
      }
      else if (k === "Tab") {
        e.preventDefault();
        const usable = CATS.filter((id) => !(this.dialog?.foldersOnly && id !== "folder"));
        const i = usable.indexOf(this.cat);
        this.cat = usable[(i + (e.shiftKey ? usable.length - 1 : 1)) % usable.length]; this.sel = 0; this.render();
      }
    }
  }
  Pane.define("pane-files", PaneFiles);
})();
