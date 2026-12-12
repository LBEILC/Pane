// 长页面（对比页、试验页）的自绘滚动条：隐藏原生滚动条，右侧悬浮细条，滚动或悬停时出现。
// 用法：<html class="page-scroll"> 并在 body 末尾引入本文件；样式见 style.css 的 .page-scroll / #page-sb。
(() => {
  const sb = document.createElement("div");
  sb.className = "sb";
  sb.id = "page-sb";
  sb.innerHTML = '<div class="sb-thumb"></div>';
  document.body.append(sb);
  const thumb = sb.firstChild;
  const PAD = 6;
  let timer = 0, drag = null, track = 0, th = 0;
  const se = document.scrollingElement;
  function layout() {
    const sh = se.scrollHeight, ch = innerHeight, st = se.scrollTop;
    sb.classList.toggle("none", sh <= ch + 1);
    track = ch - PAD * 2;
    th = Math.max(28, (track * ch) / sh);
    thumb.style.height = th + "px";
    thumb.style.transform = `translateY(${PAD + ((track - th) * st) / Math.max(1, sh - ch)}px)`;
  }
  function flash() {
    layout();
    sb.classList.add("show");
    clearTimeout(timer);
    timer = setTimeout(() => { if (!drag && !sb.matches(":hover")) sb.classList.remove("show"); }, 1000);
  }
  addEventListener("scroll", flash, { passive: true });
  addEventListener("resize", layout);
  sb.addEventListener("pointerenter", () => { layout(); sb.classList.add("show"); clearTimeout(timer); });
  sb.addEventListener("pointerleave", flash);
  thumb.addEventListener("pointerdown", (e) => {
    if (e.button !== 0) return;
    e.preventDefault();
    thumb.setPointerCapture(e.pointerId);
    drag = { y: e.clientY, st: se.scrollTop };
    sb.classList.add("dragging");
  });
  thumb.addEventListener("pointermove", (e) => {
    if (drag) se.scrollTop = drag.st + ((e.clientY - drag.y) * (se.scrollHeight - innerHeight)) / Math.max(1, track - th);
  });
  const end = () => { drag = null; sb.classList.remove("dragging"); flash(); };
  thumb.addEventListener("pointerup", end);
  thumb.addEventListener("pointercancel", end);
  layout();
})();
