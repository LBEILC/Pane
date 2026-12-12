// 状态标签 <pane-tag kind="danger">已有同名文件</pane-tag>：kind = danger（出错）/ success（完成）/ chip（设置行尾的小标签：版本号、大小），
// 不写是普通说明。label-key 从界面文案取字。
(() => {
  "use strict";
  class PaneTag extends HTMLElement {
    static observedAttributes = ["kind"];
    connectedCallback() { this.sync(); Pane.whenParsed(() => this.init()); }
    init() {
      const key = this.getAttribute("label-key");
      if (key) this.textContent = Pane.t(key);
      this.sync();
    }
    attributeChangedCallback() { this.sync(); }
    sync() { this.className = ["tag", this.getAttribute("kind")].filter(Boolean).join(" "); }
  }
  Pane.define("pane-tag", PaneTag);
})();
