// 滚动区边缘渐隐（2026-11-26）：给 .pane-scroll / [data-fade] 元素按滚动位置加 fade-top / fade-bottom。样式见 scroll-fade.css。
(() => {
  "use strict";
  const SEL = ".pane-scroll, [data-fade]";
  const tracked = new WeakSet();
  const resize = new ResizeObserver(entries => { for (const e of entries) update(e.target); });
  function update(el) {
    const top = el.scrollTop > 0.5, bottom = el.scrollTop + el.clientHeight < el.scrollHeight - 0.5;
    el.classList.toggle("fade-top", top);
    el.classList.toggle("fade-bottom", bottom);
  }
  function track(el) {
    if (tracked.has(el)) return;
    tracked.add(el);
    el.addEventListener("scroll", () => update(el), { passive: true });
    resize.observe(el);
    // 内容变了（列表重画）也要重算
    new MutationObserver(() => update(el)).observe(el, { childList: true, subtree: true });
    update(el);
  }
  function scan(root) {
    if (root.nodeType !== 1) return;
    if (root.matches(SEL)) track(root);
    for (const el of root.querySelectorAll(SEL)) track(el);
  }
  const start = () => { scan(document.body); new MutationObserver(ms => { for (const m of ms) for (const n of m.addedNodes) scan(n); }).observe(document.body, { childList: true, subtree: true }); };
  if (document.body) start(); else document.addEventListener("DOMContentLoaded", start);
  window.PaneScrollFade = { update };
})();
