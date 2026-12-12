// 词块 <pane-wordchip kind="phone">138 0013 8000</pane-wordchip>：分词窗口里拆开的一块文字。
//   kind：word 普通词；punct 标点（只显示字、不带底，拖选时默认跳过）；link / mail / phone / num 整块，前面带 13 的小图标。
//   selected：选中（主题色淡底 28% + 描边 60%，选择状态允许用主题色）；focus：键盘光标（外圈 2px 主题色 70%）。
// 点选、拖选由放词块的窗口统一处理（拖动要跨块），这里只管样子。多块放在 <div class="words"> 里自动换行，原文换行用 <i class="br">。
// WinUI：Views/Controls/WordChip。
(() => {
  "use strict";
  const ICON = { link: "link", mail: "mail", phone: "phone", num: "hash" };
  class PaneWordchip extends HTMLElement {
    static observedAttributes = ["kind", "selected", "focus"];

    connectedCallback() { this.dataset.kind = this.getAttribute("kind") ?? "word"; this.sync(); Pane.whenParsed(() => this.init()); }

    init() {
      if (!this.isConnected) return;
      if (!this.hasAttribute("data-text")) this.setAttribute("data-text", this.textContent);
      this.render();
    }

    attributeChangedCallback(name) {
      if (!this.isConnected || !this.hasAttribute("data-text")) return;
      if (name === "kind") this.render(); else this.sync();
    }

    render() {
      const kind = this.getAttribute("kind") ?? "word";
      this.dataset.kind = kind;
      this.innerHTML = (ICON[kind] ? Pane.icon(ICON[kind]) : "") + Pane.esc(this.getAttribute("data-text"));
      this.sync();
    }

    sync() {
      this.classList.add("wordchip");
      this.setAttribute("aria-pressed", String(Pane.flag(this, "selected")));
      this.classList.toggle("focus", Pane.flag(this, "focus"));
    }
  }
  Pane.define("pane-wordchip", PaneWordchip);
})();
