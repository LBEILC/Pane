// 页码点 <pane-pager count="3" index="0">：分页内容（超级面板常用应用多于一页时）下面的一排小圆点。
// 每页一个 6 的圆点（text-3、半透明），当前页的点（text-1）滑过去（--dur-normal + --ease-glide，同选中高亮）；
// 每个点占 14 × 16 的点击区，点一下翻到那一页，触发 pick（event.detail.index）。只有 1 页时整个不显示。
// 属性 / 属性值：count 页数、index 当前页（从 0 起）；改 index 时当前页的点滑过去。不用主题色（只是位置指示）。
// WinUI：Views/Controls/PanePager。
(() => {
  "use strict";
  class PanePager extends HTMLElement {
    static observedAttributes = ["count", "index"];

    connectedCallback() { this.classList.add("pager"); this.render(false); }
    attributeChangedCallback(name) { if (this.isConnected) this.render(name === "index"); }

    get count() { return Math.max(0, Number(this.getAttribute("count")) || 0); }
    set count(v) { this.setAttribute("count", String(v)); }
    get index() { return Math.min(Math.max(0, Number(this.getAttribute("index")) || 0), Math.max(0, this.count - 1)); }
    set index(v) { this.setAttribute("index", String(v)); }

    render(animate) {
      const n = this.count;
      this.hidden = n < 2;
      if (this.built !== n) {
        this.built = n;
        this.innerHTML = `<span class="pager-in">` + Array.from({ length: n }, (_, i) => `<button type="button" data-p="${i}" title="${Pane.esc(Pane.t("SuperPanel_Page", i + 1))}" aria-label="${Pane.esc(Pane.t("SuperPanel_Page", i + 1))}"><i></i></button>`).join("") + `<b class="pager-cur"></b></span>`;
        this.onclick = (e) => {
          const b = e.target.closest("button[data-p]");
          if (b && +b.dataset.p !== this.index) this.dispatchEvent(new CustomEvent("pick", { bubbles: true, detail: { index: +b.dataset.p } }));
        };
        animate = false;
      }
      const cur = this.querySelector(".pager-cur");
      if (!cur) return;
      if (!animate) cur.style.transition = "none";
      cur.style.transform = `translateX(${this.index * 14}px)`;
      this.querySelectorAll("button").forEach((b, i) => b.setAttribute("aria-current", i === this.index ? "page" : "false"));
      if (!animate) { cur.getBoundingClientRect(); cur.style.transition = ""; }
    }
  }
  Pane.define("pane-pager", PanePager);
})();
