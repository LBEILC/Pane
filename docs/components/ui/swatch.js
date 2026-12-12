// 主题色色块 <pane-swatch color="#5874c9" label-key="Settings_Accent_MistBlue" pressed>（WinUI：SettingsView.Controls.cs 的 Swatch）。
//   占 34 见方，里面 26 的圆（1px 白 25% 细边）；选中时外圈 2px 同色环（和色块隔 2px）。色块之间间距 8（放进 .swatches）。
//   点了发 click，页面把 pressed 换到这一块；按下缩小用令牌 --press-scale-swatch。
(() => {
  "use strict";
  class PaneSwatch extends HTMLElement {
    static observedAttributes = ["pressed", "color"];
    connectedCallback() {
      if (this.built) return;
      this.built = true;
      this.tabIndex = 0;
      this.setAttribute("role", "button");
      const key = this.getAttribute("label-key");
      const label = key ? Pane.t(key) : this.getAttribute("label") || "";
      if (label) { this.title = label; this.setAttribute("aria-label", label); }
      this.innerHTML = `<span></span>`;
      this.addEventListener("keydown", (e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); this.click(); } });
      this.paint();
    }
    attributeChangedCallback() { if (this.built) this.paint(); }
    paint() {
      this.style.setProperty("--swatch", this.getAttribute("color"));
      this.setAttribute("aria-pressed", this.hasAttribute("pressed"));
    }
  }
  Pane.define("pane-swatch", PaneSwatch);
})();
