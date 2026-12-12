// 标签式开关 <pane-toggle pressed>正则</pane-toggle>：一组可以同时开的小选项，点一下切换，触发 change（event.detail.pressed）。
// label-key 从界面文案取字。开着用主题色淡底 + 描边（控件状态，允许用主题色）。
(() => {
  "use strict";
  class PaneToggle extends HTMLElement {
    static observedAttributes = ["pressed"];

    connectedCallback() { this.classList.add("tog"); this.sync(); Pane.whenParsed(() => this.init()); }

    init() {
      if (this.built || !this.isConnected) return;
      this.built = true;
      const key = this.getAttribute("label-key");
      if (key) this.textContent = Pane.t(key);
      this.className = "tog";
      this.setAttribute("role", "button");
      this.tabIndex = 0;
      this.sync();
      const flip = () => {
        this.pressed = !this.pressed;
        this.dispatchEvent(new CustomEvent("change", { bubbles: true, detail: { pressed: this.pressed } }));
      };
      this.addEventListener("click", flip);
      this.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); flip(); } });
    }

    attributeChangedCallback() { if (this.built) this.sync(); }
    get pressed() { return Pane.flag(this, "pressed"); }
    set pressed(v) { if (v) this.setAttribute("pressed", ""); else this.removeAttribute("pressed"); }
    sync() { this.setAttribute("aria-pressed", String(this.pressed)); }
  }
  Pane.define("pane-toggle", PaneToggle);
})();
