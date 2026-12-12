// 提示气泡（WinUI 的 ToolTip）：带 title 的元素悬停时显示玻璃气泡；title 搬到 data-tip，避免系统气泡同时出现，
// 没有无障碍名称的元素顺手补上 aria-label。首次悬停等 450 ms，刚隐藏 400 ms 内移到别的元素上立刻显示。各页引入 ui/index.js 即生效。
(() => {
  "use strict";
  const start = () => {
    const tip = document.createElement("div");
    tip.className = "pane-tip glass";
    tip.setAttribute("role", "tooltip");
    document.body.append(tip);
    const DELAY = 450;      // 首次悬停的等待
    const WARM = 400;       // 刚隐藏后这么久内移到别的元素上，立刻显示
    let target = null, timer = 0, lastHide = 0;

    function adopt(el) {
      // 把 title 搬到 data-tip；没有无障碍名称的，顺手补上
      if (el.hasAttribute("title")) {
        const t = el.getAttribute("title");
        el.removeAttribute("title");
        if (t) {
          el.dataset.tip = t;
          if (!el.getAttribute("aria-label") && !el.textContent.trim()) el.setAttribute("aria-label", t);
        }
      }
      return el.dataset.tip;
    }

    function showTip(el) {
      const text = el.dataset.tip;
      if (!text || !el.isConnected) return;
      tip.textContent = text;
      tip.classList.remove("below");
      tip.style.left = "0px";
      tip.style.top = "0px";
      const r = el.getBoundingClientRect();
      const w = tip.offsetWidth, h = tip.offsetHeight;
      let top = r.top - h - 8;
      if (top < 8) { top = r.bottom + 8; tip.classList.add("below"); }
      tip.style.left = Math.max(8, Math.min(r.left + r.width / 2 - w / 2, innerWidth - w - 8)) + "px";
      tip.style.top = top + "px";
      tip.classList.add("open");
    }

    function hideTip() {
      clearTimeout(timer);
      if (tip.classList.contains("open")) lastHide = performance.now();
      tip.classList.remove("open");
      target = null;
    }

    document.addEventListener("pointerover", (e) => {
      if (e.pointerType !== "mouse") return;
      const el = e.target.closest("[title], [data-tip]");
      if (!el || el === target) return;
      if (!adopt(el)) return;
      hideTip();
      target = el;
      const warm = performance.now() - lastHide < WARM;
      timer = setTimeout(() => showTip(el), warm ? 0 : DELAY);
    });
    document.addEventListener("pointerout", (e) => {
      if (target && !target.contains(e.relatedTarget)) hideTip();
    });
    ["pointerdown", "keydown", "wheel"].forEach((t) => addEventListener(t, () => { if (target) { hideTip(); lastHide = 0; } }, true));
    addEventListener("scroll", hideTip, true);
    addEventListener("blur", hideTip);
  };
  if (document.body) start(); else addEventListener("DOMContentLoaded", start);
})();
