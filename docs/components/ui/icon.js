// 图标 <pane-icon name="search" size="16">：Lucide 线框图标（1.75 线宽，颜色跟着文字色走）。
// size 不写就跟着外层 CSS 给的宽高。WinUI：Views/Controls/PaneIcon（图形表由 icons/lucide-to-xaml.cjs 生成）。
// filled：把图形内部填满（Lucide 没有实心版，「已固定」这类开启状态用）。
(() => {
  "use strict";
  class PaneIcon extends HTMLElement {
    static observedAttributes = ["name", "size"];
    connectedCallback() { this.render(); }
    attributeChangedCallback() { if (this.isConnected) this.render(); }
    render() {
      const size = this.getAttribute("size");
      this.innerHTML = Pane.icon(this.getAttribute("name") ?? "", size);
      this.style.display = "inline-grid";
      this.style.placeItems = "center";
      this.style.flex = "none";
      if (size) { this.style.width = this.style.height = size + "px"; }
      this.firstElementChild.style.fill = Pane.flag(this, "filled") ? "currentColor" : "";
    }
  }
  Pane.define("pane-icon", PaneIcon);
})();
