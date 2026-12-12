// 滑杆 <pane-slider>（WinUI：Views/Controls/PaneSlider）。
//   <pane-slider min="0" max="1" step="0.01" value="0.42" label-key="Settings_GlassOpacity"></pane-slider>
//   轨道 180 宽、4 高（控件底 + 描边），已填充的部分用主题色、填到圆钮中心；圆钮 16 白色，按住放大到 1.15；停用（disabled）0.4。
//   el.value 读写；拖动时发 input（WinUI ValueChanged，实时生效），松开或方向键改动后发 change（Committed，再存盘）——
//   两个事件都是里面原生 <input type="range"> 冒上来的，方向键 ←→ 按 step 走。
(() => {
  "use strict";
  const TRACK = 180, THUMB = 16;

  class PaneSlider extends HTMLElement {
    static observedAttributes = ["disabled", "value"];
    connectedCallback() {
      if (this.input) return;
      const i = document.createElement("input");
      i.type = "range";
      for (const a of ["min", "max", "step"]) if (this.hasAttribute(a)) i.setAttribute(a, this.getAttribute(a));
      if (this.hasAttribute("value")) i.value = this.getAttribute("value");
      const key = this.getAttribute("label-key");
      const label = key ? Pane.t(key) : this.getAttribute("label");
      if (label) i.setAttribute("aria-label", label);
      i.disabled = this.hasAttribute("disabled");
      i.addEventListener("input", () => this.paint());
      this.append(i);
      this.input = i;
      this.paint();
    }
    attributeChangedCallback(name) {
      if (!this.input) return;
      if (name === "disabled") this.input.disabled = this.hasAttribute("disabled");
      if (name === "value") { this.input.value = this.getAttribute("value"); this.paint(); }
    }
    get value() { return this.input ? +this.input.value : +(this.getAttribute("value") ?? 0); }
    set value(v) { if (this.input) { this.input.value = v; this.paint(); } else this.setAttribute("value", v); }
    // 填充宽度 = 圆钮中心（WinUI：THUMB / 2 + p × (TRACK − THUMB)，最少 4）
    paint() {
      const i = this.input, span = +i.max - +i.min;
      const p = span > 0 ? (+i.value - +i.min) / span : 0;
      this.style.setProperty("--fill", Math.max(4, THUMB / 2 + p * (TRACK - THUMB)) + "px");
    }
  }
  Pane.define("pane-slider", PaneSlider);
})();
