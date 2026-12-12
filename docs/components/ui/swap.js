// 内容切换（2026-12-11 用户录屏：AI「服务方式」切换时分段滑块有动画，下面整片内容在一帧里被换掉）。
// 分段、开关或选项一变，就用另一组行顶替原来那组行：把会被顶替的那一块包进 data-swap 容器，切换时整页照常重建，
// Pane.swap 在重建前后对上同名的容器，做这样的交接（时长 --dur-normal，曲线 --ease-smooth）：
//   · 容器高度从旧内容的高度过渡到新内容的高度（超出裁掉），下面的分组、行跟着平滑让位；
//   · 旧内容叠在顶上 0.4 倍时长淡出；新内容逐行错开淡入（0.08 倍时长后开始，逐行每行晚 0.04 倍、最多共晚 0.16 倍，每行 0.6 倍时长）；
//   · 页面已滚到底附近、内容变矮时，滚动位置按同一进度走到终点，不先往上冲再往回跳；
//   · 过渡中再切一次：正在动的容器停在当前这一帧（高度、透明度原样留下），当作新的「旧内容」接着交接，不叠残影、不卡半截；
//   · 动效「关闭」（--motion-speed 为 0）时直接换，不过渡。
// 写法：
//   <div class="swap" data-swap="ai-source">…被顶替的几行…</div>            放在 .rows 里（行间分隔线照常）
//   <div class="swap" data-swap="ai-source.models">…整组 pane-group…</div>   放在分组之间（一整组出现 / 消失）
//   Pane.swap(滚动容器, "ai-source", () => { 改状态; 重建; })              名字等于它或以「它.」开头的容器一起过渡（共用一条进度，滚动只算一次）
//   <span data-swap-text="ai-source">说明</span>                            容器外跟着换字的说明：字变了就和新内容一起淡入
// 两种状态下容器都要建出来（没有内容就空着），不然对不上、直接换。
// WinUI：SettingsView.Layout.cs 的 Swap / SwapGroups / BeginSwap（Seg 带 swap 键时连分段控件一起接过去，滑块不被重建截断）。
(() => {
  "use strict";
  const Pane = (window.Pane ??= {});
  const EASE = "cubic-bezier(0.2, 0, 0, 1)";
  const live = new WeakMap();   // 正在过渡的容器 → 它身上的动画

  // cubic-bezier(0.2, 0, 0, 1) 在时间进度 x 处的值（滚动跟随用，和高度同一条曲线）
  const smooth = (x) => {
    if (x <= 0) return 0; if (x >= 1) return 1;
    let lo = 0, hi = 1, u = x;
    for (let i = 0; i < 24; i++) { u = (lo + hi) / 2; if (3 * (1 - u) * (1 - u) * u * 0.2 + u * u * u < x) lo = u; else hi = u; }
    return 3 * (1 - u) * u * u + u * u * u;
  };

  // 停在当前这一帧：动画值写成内联样式再撤掉动画（叠在里面的更旧一层也一样停住）
  function freeze(el) {
    const anims = live.get(el);
    if (!anims) return;
    live.delete(el);
    for (const a of anims) { try { a.commitStyles(); } catch { /* 元素已不在页面上 */ } a.cancel(); }
  }

  let follow = 0;   // 正在跟滚的那一次（新的一次接手时停掉旧的）

  Pane.swap = (scroller, name, change) => {
    const raw = parseFloat(getComputedStyle(document.documentElement).getPropertyValue("--motion-speed"));
    const speed = Number.isFinite(raw) ? raw : 1;
    const ours = (n) => n === name || n.startsWith(name + ".");
    const before = new Map();
    cancelAnimationFrame(follow);
    scroller.querySelectorAll("[data-swap]").forEach((el) => {
      if (!ours(el.dataset.swap)) return;
      freeze(el);
      before.set(el.dataset.swap, { el, h: el.offsetHeight, w: el.offsetWidth });
    });
    // 跟着换字的说明（切换行自己的说明「免配置…」↔「使用自己的 API Key…」）：字变了就和新内容一起淡入
    const texts = [...scroller.querySelectorAll("[data-swap-text]")].filter((el) => ours(el.dataset.swapText)).map((el) => el.textContent);
    const top = scroller.scrollTop, room = scroller.scrollHeight - scroller.clientHeight;
    change();
    if (speed <= 0 || before.size === 0) return;
    const ms = 220 * speed;
    [...scroller.querySelectorAll("[data-swap-text]")].filter((el) => ours(el.dataset.swapText)).forEach((el, i) => {
      if (texts[i] !== undefined && texts[i] !== el.textContent) el.animate([{ opacity: 0 }, { opacity: 1 }], { duration: ms * 0.6, delay: ms * 0.08, easing: EASE, fill: "backwards" });
    });
    const plays = [];
    let delta = 0;
    before.forEach((b, key) => {
      const after = scroller.querySelector(`[data-swap="${CSS.escape(key)}"]`);
      if (!after || b.el.isConnected) return;   // 没重建（同一个元素还在）：不用交接
      const h1 = after.offsetHeight;
      delta += h1 - b.h;
      plays.push({ b, after, h1 });
    });
    for (const { b, after, h1 } of plays) {
      const old = b.el, kids = [...after.children];
      const fade = getComputedStyle(old).opacity;
      old.removeAttribute("data-swap");
      old.inert = true;
      Object.assign(old.style, { position: "absolute", left: "0", top: "0", width: b.w + "px", height: b.h + "px", margin: "0", overflow: "hidden", pointerEvents: "none" });
      after.classList.add("swapping");
      after.append(old);
      const anims = [after.animate([{ height: b.h + "px" }, { height: h1 + "px" }], { duration: ms, easing: EASE })];
      anims.push(old.animate([{ opacity: fade }, { opacity: 0 }], { duration: ms * 0.4, easing: EASE, fill: "forwards" }));
      // 逐行错开：第一行 0.08 倍时长后开始（高度曲线前段很快，晚了中间会露出一片空白），最后一行最多再晚 0.16 倍，每行 0.6 倍时长
      const step = kids.length > 1 ? Math.min(ms * 0.04, ms * 0.16 / (kids.length - 1)) : 0;
      kids.forEach((k, i) => anims.push(k.animate([{ opacity: 0 }, { opacity: 1 }], { duration: ms * 0.6, delay: ms * 0.08 + i * step, easing: EASE, fill: "backwards" })));
      live.set(after, anims);
      Promise.all(anims.map((a) => a.finished)).then(() => {
        old.remove();
        after.classList.remove("swapping");
        live.delete(after);
      }, () => {});
    }
    // 重建时滚动位置已经按新高度夹过：容器先回到原高度，再放回原位置；变矮且滚到底附近时按同一进度滚到终点
    scroller.scrollTop = top;
    const end = delta < 0 ? Math.min(top, room + delta) : top;
    if (end < top && plays.length) {
      const grow = live.get(plays[0].after)[0];
      const step = () => {
        if (grow.playState !== "running") { scroller.scrollTop = end; return; }
        scroller.scrollTop = top + (end - top) * smooth((grow.currentTime ?? 0) / ms);
        follow = requestAnimationFrame(step);
      };
      follow = requestAnimationFrame(step);
    }
  };
})();
