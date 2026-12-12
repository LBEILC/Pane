// 分段选择 <pane-seg value="smart">：一组互斥的选项，选中底平滑滑过去；改了会触发 change 事件（event.detail.value，元素的 value 也会更新）。
//   <pane-seg value="smart" label="拼接方式">
//     <option value="smart">连起来</option>
//     <option value="space" label-key="Words_JoinSpace"></option>   ← label-key：从界面文案取字
//   </pane-seg>
// 只有一种高度（同 WinUI，整体 32）。text="xs" 只把字号改小（分词窗口的拼接方式，WinUI 也是这样传字号）。WinUI：Views/Controls/PaneSegmented。
(() => {
  "use strict";
  class PaneSeg extends HTMLElement {
    connectedCallback() { this.className = "seg" + (this.getAttribute("text") === "xs" ? " xs" : ""); Pane.whenParsed(() => this.init()); }

    init() {
      if (this.built || !this.isConnected) return;
      this.built = true;
      const options = [...this.querySelectorAll("option")].map((o) => ({
        value: o.value,
        label: o.getAttribute("label-key") ? Pane.t(o.getAttribute("label-key")) : o.textContent.trim(),
      }));
      this.className = "seg" + (this.getAttribute("text") === "xs" ? " xs" : "");
      this.setAttribute("role", "radiogroup");
      if (this.getAttribute("label")) this.setAttribute("aria-label", this.getAttribute("label"));
      this.innerHTML = options.map((o) => `<button type="button" role="radio" data-v="${Pane.esc(o.value)}" data-label="${Pane.esc(o.label)}">${Pane.esc(o.label)}</button>`).join("");
      this.hl = Pane.highlight(this);
      this.addEventListener("click", (e) => {
        const b = e.target.closest("button[data-v]");
        if (!b || b.dataset.v === this.value) return;
        this.value = b.dataset.v;
        this.dispatchEvent(new CustomEvent("change", { bubbles: true, detail: { value: this.value } }));
      });
      this.sync(false);
      // 字体和布局就绪后再量一次（第一次渲染时宽度可能还没算好）；之后尺寸变了也跟着
      requestAnimationFrame(() => this.sync(false));
      new ResizeObserver(() => this.sync(false)).observe(this);
    }

    get value() { return this.getAttribute("value") ?? this.querySelector("button[data-v]")?.dataset.v ?? ""; }
    set value(v) { this.setAttribute("value", v); this.sync(true); }

    sync(animate) {
      if (!this.hl) return;
      let on = null;
      for (const b of this.querySelectorAll("button[data-v]")) {
        const pressed = b.dataset.v === this.value;
        b.setAttribute("aria-checked", String(pressed));
        b.setAttribute("aria-pressed", String(pressed));
        if (pressed) on = b;
      }
      this.hl.move(on, animate);
    }
  }
  Pane.define("pane-seg", PaneSeg);
})();
