// 开关 <pane-switch checked label="复制后关闭窗口">：点一下切换，触发 change（event.detail.checked）；disabled 时变灰不响应。
// 主题色只出现在「开」的轨道上。WinUI：Views/Controls/PaneSwitch。
(() => {
  "use strict";
  class PaneSwitch extends HTMLElement {
    static observedAttributes = ["checked", "disabled"];

    connectedCallback() {
      if (this.built) return;
      this.built = true;
      this.className = "switch";
      this.setAttribute("role", "switch");
      if (this.getAttribute("label")) this.setAttribute("aria-label", this.getAttribute("label"));
      this.sync();
      const flip = () => {
        if (this.disabled) return;
        this.checked = !this.checked;
        this.dispatchEvent(new CustomEvent("change", { bubbles: true, detail: { checked: this.checked } }));
      };
      this.addEventListener("click", flip);
      this.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); flip(); } });
    }

    attributeChangedCallback() { if (this.built) this.sync(); }
    get checked() { return Pane.flag(this, "checked"); }
    set checked(v) { if (v) this.setAttribute("checked", ""); else this.removeAttribute("checked"); }
    get disabled() { return Pane.flag(this, "disabled"); }

    sync() {
      this.setAttribute("aria-checked", String(this.checked));
      this.setAttribute("aria-disabled", String(this.disabled));
      this.tabIndex = this.disabled ? -1 : 0;
    }
  }
  Pane.define("pane-switch", PaneSwitch);
})();
