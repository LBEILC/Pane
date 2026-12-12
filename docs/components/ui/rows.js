// 设置分组和设置行：设置页、引导页里「一组圆角底板，里面一行一行」的写法。照 WinUI 的 Views/SettingsView.Layout.cs（Group / Row / ListRow）。
//
//   <pane-group title="外观" note="说明小字">            标题和说明也可以用子元素 <span slot="title"> / <span slot="note">（要带链接、代码时）
//     <pane-row label="主题" desc="跟随系统时…">控件…</pane-row>          控件直接写在里面，排在行尾（间距 8）
//     <pane-row label-key="Settings_Theme">…</pane-row>                   label-key / desc-key：从界面文案取字
//     <pane-row sub>…</pane-row>  <pane-row disabled>…</pane-row>        sub：缩进的从属行；disabled：文字变淡
//     <pane-list-row icon="folder" label="下载" sub="D:\下载" mono>行尾按钮…</pane-list-row>   列表行（常用文件、网页搜索、手势…）
//   </pane-group>
//   drop="files"：这一组能把文件拖进来（底板加 .drop-zone，见 components.css）。
//   <span slot="tail">…</span>：放在底板和说明后面的内容（如跟着切换出现 / 消失的说明 <div class="swap">，ui/swap.js）。
// 模板字符串里拼的页面用 Pane.rows.row(label, desc, 控件HTML, cls) / Pane.rows.group(title, 行HTML, note, drop)，产出的就是上面的标签。
// 组件生成的结构和类名（.group / .rows / .srow / .lrow …）照旧，页面里针对这些类名的版式不用改。
(() => {
  "use strict";
  const take = (host, slot) => { const el = host.querySelector(`:scope > [slot="${slot}"]`); if (el) el.remove(); return el; };
  const text = (host, name) => (host.hasAttribute(`${name}-key`) ? Pane.esc(Pane.t(host.getAttribute(`${name}-key`))) : host.hasAttribute(name) ? Pane.esc(host.getAttribute(name)) : "");

  // 设置行：左边标题 + 说明，右边控件。最低 56、内边距 10 14、列间 16；标题 md text-1，说明 xs text-3 行高 18、离标题 2
  class PaneRow extends HTMLElement {
    connectedCallback() { if (!this.built) Pane.whenParsed(() => this.build()); }
    build() {
      if (this.built || !this.isConnected) return;
      this.built = true;
      this.classList.add("srow");
      if (this.hasAttribute("sub")) this.classList.add("sub");
      if (Pane.flag(this, "disabled")) this.classList.add("disabled");
      const label = take(this, "label"), desc = take(this, "desc");
      const ctl = document.createElement("div");
      ctl.className = "srow-ctl";
      ctl.append(...this.childNodes);
      const t = document.createElement("div");
      t.className = "srow-text";
      const d = desc ? desc.innerHTML : text(this, "desc");
      t.innerHTML = `<div class="srow-label">${label ? label.innerHTML : text(this, "label")}</div>` + (d ? `<div class="srow-desc">${d}</div>` : "");
      this.append(t, ctl);
    }
  }

  // 列表行：行首 30 的图块（圆角 8、控件底 + 描边、图形 16）+ 标题 / 副标题 + 行尾按钮。最低 48、内边距 8 14、列间 12，行尾按钮间距 6
  class PaneListRow extends HTMLElement {
    connectedCallback() { if (!this.built) Pane.whenParsed(() => this.build()); }
    build() {
      if (this.built || !this.isConnected) return;
      this.built = true;
      this.classList.add("lrow");
      const lead = take(this, "lead"), label = take(this, "label"), sub = take(this, "sub");
      const tail = document.createElement("div");
      tail.className = "lrow-tail";
      tail.append(...this.childNodes);
      const head = lead ?? Object.assign(document.createElement("span"), { className: "ic", innerHTML: Pane.icon(this.getAttribute("icon") || "doc") });
      const t = document.createElement("div");
      t.className = "lrow-text";
      const s = sub ? sub.innerHTML : text(this, "sub");
      t.innerHTML = `<div class="lrow-label">${label ? label.innerHTML : text(this, "label")}</div>` + (s ? `<div class="lrow-sub${this.hasAttribute("mono") ? " mono" : ""}">${s}</div>` : "");
      this.append(head, t, tail);
    }
  }

  // 分组：标题（sm 半粗 text-2，离底板 8）+ 圆角底板（控件底 + 描边，行间分隔线）+ 说明（xs text-3，行高 18，上 6）。组间 20，第一组上 8
  class PaneGroup extends HTMLElement {
    connectedCallback() { if (!this.built) Pane.whenParsed(() => this.build()); }
    build() {
      if (this.built || !this.isConnected) return;
      this.built = true;
      this.classList.add("group");
      const title = take(this, "title"), note = take(this, "note"), tail = take(this, "tail");
      const rows = document.createElement("div");
      rows.className = "rows";
      const drop = this.getAttribute("drop");
      if (drop) { rows.classList.add("drop-zone"); rows.dataset.drop = drop; rows.dataset.hint = this.getAttribute("drop-hint") || "松开添加"; }
      rows.append(...this.childNodes);
      const t = title ? title.innerHTML : text(this, "title");
      if (t) this.append(Object.assign(document.createElement("h3"), { className: "group-title", innerHTML: t }));
      this.append(rows);
      const n = note ? note.innerHTML : text(this, "note");
      if (n) this.append(Object.assign(document.createElement("p"), { className: "group-note", innerHTML: n }));
      if (tail) this.append(...tail.childNodes);
    }
  }

  // 模板字符串用的写法（参数里的 HTML 原样放进去，和原来设置页的 row / group 一样）
  Pane.rows = {
    row: (label, desc, ctl = "", cls = "") =>
      `<pane-row${/\bsub\b/.test(cls) ? " sub" : ""}${/\bdisabled\b/.test(cls) ? " disabled" : ""}${cls.replace(/\b(sub|disabled)\b/g, "").trim() ? ` class="${cls.replace(/\b(sub|disabled)\b/g, "").trim()}"` : ""}>` +
      `<span slot="label">${label}</span>${desc ? `<span slot="desc">${desc}</span>` : ""}${ctl}</pane-row>`,
    group: (title, inner, note = "", drop = "", tail = "") =>
      `<pane-group${drop ? ` drop="${drop}"` : ""}>${title ? `<span slot="title">${title}</span>` : ""}${note ? `<span slot="note">${note}</span>` : ""}${tail ? `<span slot="tail">${tail}</span>` : ""}${inner}</pane-group>`,
  };

  Pane.define("pane-row", PaneRow);
  Pane.define("pane-list-row", PaneListRow);
  Pane.define("pane-group", PaneGroup);
})();
