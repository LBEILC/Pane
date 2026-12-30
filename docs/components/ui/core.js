// Pane 原型组件的共用工具。每个组件一个文件（ui/<名字>.js + .css），都挂在 window.Pane 上。
// 组件是浏览器原生的自定义元素，用 light DOM（不用 Shadow DOM），令牌（tokens.css）和全局样式照常生效。
// 不需要构建步骤：页面在 <head> 里引入 ui/index.js 即可，双击打开和本地预览服务都能用。
(() => {
  "use strict";
  const Pane = (window.Pane ??= {});

  // ---------- 图标：Lucide 图形表（icons/lucide.js 生成的 window.LUCIDE） ----------
  /** 返回一段 <svg> 字符串；size 是边长（像素），不传就跟着 CSS 走。 */
  Pane.icon = (name, size) => {
    const body = window.LUCIDE?.[name] ?? "";
    const wh = size ? ` width="${size}" height="${size}"` : "";
    return `<svg viewBox="0 0 24 24"${wh} aria-hidden="true">${body}</svg>`;
  };

  // ---------- 文案：从真实界面的资源导出（ui/strings.g.js），新功能还没进资源的写在 ui/strings.draft.js ----------
  /** 界面语言：<html lang="zh-Hant"> 用繁体，其余用简体。 */
  Pane.lang = () => (document.documentElement.lang === "zh-Hant" ? "zh-Hant" : "zh-Hans");
  /**
   * 按键名取一句界面文字，{0}、{1}… 换成参数。找不到时依次退回：简体、草稿、键名本身（一眼能看出漏了）。
   * 例：Pane.t("Words_Count", 3, 12) → 「已选 3 块 · 12 字」
   */
  Pane.t = (key, ...args) => {
    const all = window.PANE_STRINGS ?? {};
    const text = all[Pane.lang()]?.[key] ?? all["zh-Hans"]?.[key] ?? window.PANE_STRINGS_DRAFT?.[key] ?? key;
    return args.length ? format(text, args) : text;
  };
  // {0}、{0:N0}（千分位整数，同 .NET 的 N0）换成参数
  const format = (text, args) => text.replace(/\{(\d+)(?::([^}]*))?\}/g, (m, i, spec) => {
    if (i >= args.length) return m;
    const v = args[i];
    return spec === "N0" && typeof v === "number" ? Math.round(v).toLocaleString("en-US") : String(v);
  });
  /**
   * 带名字的句子（WinUI Strings.FormatName）：资源里名字两边按「中英文之间加空格」写好空格（「用 {0} 搜索」），
   * 名字以中文开头或结尾时去掉那一侧的空格（「用百度搜索」）。例：Pane.tName("Launcher_SearchWithQuery", "Google", "报价")
   */
  Pane.tName = (key, name, ...rest) => {
    const wide = (c) => /[⺀-鿿豈-﫿＀-￯]/.test(c ?? "");
    let text = Pane.t(key);
    if (wide(name[0])) text = text.replace(" {0}", "{0}");
    if (wide(name[name.length - 1])) text = text.replace("{0} ", "{0}");
    return format(text, [name, ...rest]);
  };

  // ---------- 组合键 ----------
  /**
   * 把按键写法拆成键帽序列，和 WinUI 的 KeyHints 按键数组同一个格式：
   * 「+」连接的是组合键（中间画「+」），空格隔开的是并排的几个键（中间不画「+」）。
   * 例：「Ctrl+Shift+Enter」→ Ctrl + Shift + Enter；「↑ ↓」→ ↑ ↓；「Shift+← →」→ Shift + ← →；「Alt+1~9」→ Alt + 1~9
   */
  Pane.splitKeys = (text) => {
    const out = [];
    String(text ?? "").trim().split(/\s+/).filter(Boolean).forEach((group, gi) => {
      if (gi > 0) out.push(" ");
      // 「+」本身作为键时写成「Plus」，避免和连接符混在一起
      group.split("+").forEach((k, i) => { if (i > 0) out.push("+"); out.push(k === "Plus" ? "+" : k); });
    });
    return out;
  };

  // ---------- 小工具 ----------
  /** 转义成可以放进 HTML 的文字。 */
  Pane.esc = (s) => String(s ?? "").replace(/[&<>"]/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]));
  /** 属性当开关读：有这个属性、且不是 "false" 就算开。 */
  Pane.flag = (el, name) => el.hasAttribute(name) && el.getAttribute(name) !== "false";
  /**
   * 要读子元素（按钮文字、分段的 <option>）的组件用它：组件在 <head> 里就定义好了，页面解析到开始标签时就会调 connectedCallback，
   * 那时子元素还没解析出来。页面还在解析就等 DOMContentLoaded，已经解析完（脚本里动态插入）就马上执行。
   */
  Pane.whenParsed = (fn) => {
    if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", fn, { once: true });
    else fn();
  };
  /** 只定义一次（同一页面被引入两次时不报错）。 */
  Pane.define = (name, cls) => { if (!customElements.get(name)) customElements.define(name, cls); };
  /** 动效速度（设置「动效」：减弱 = 0.5），组件里用 JS 做的动画按它缩放时长。 */
  Pane.motion = () => parseFloat(getComputedStyle(document.documentElement).getPropertyValue("--motion-speed")) || 1;

  // ---------- 滑动高亮（选中块 / 悬停块）：列表、格子、菜单、分段共用；WinUI：Views/Controls/SlidingHighlight ----------
  /**
   * 在容器里放一块高亮，move(el) 把它滑到 el 上（第一次直接出现，不滑）。
   * kind = "sel"（选中，中性选中底 + 细描边）或 "hover"（悬停，更淡）。容器要是定位元素（position: relative）。
   * move(el, animate, fade)：fade 为真且当前看不见时，直接放到 el 上、透明度淡入（--dur-fast --ease-smooth），不从别处滑过来；
   * hide() 本来就按 --dur-fast 淡出（刚 move 过、还在 no-anim 的那两帧里除外）。WinUI：SlidingHighlight.MoveTo(fade) / Hide(fade)。
   */
  Pane.highlight = (container, kind = "sel") => {
    const hl = document.createElement("div");
    hl.className = kind === "hover" ? "hover-hl" : "sel-hl";
    hl.style.opacity = "0";
    container.prepend(hl);
    let shown = false;
    return {
      el: hl,
      move(target, animate = true, fade = false) {
        if (!target) { hl.style.opacity = "0"; shown = false; return; }
        if (fade && !shown) {
          // 位置、尺寸不过渡，只淡入：先关过渡放好位置并刷新样式，再打开过渡改透明度
          hl.classList.add("no-anim");
          hl.style.width = target.offsetWidth + "px";
          hl.style.height = target.offsetHeight + "px";
          hl.style.transform = `translate(${target.offsetLeft}px, ${target.offsetTop}px)`;
          hl.style.opacity = "0";
          void hl.offsetWidth;
          hl.classList.remove("no-anim");
          hl.style.opacity = "1";
          shown = true;
          return;
        }
        const still = !animate || !shown;
        if (still) hl.classList.add("no-anim");
        hl.style.width = target.offsetWidth + "px";
        hl.style.height = target.offsetHeight + "px";
        hl.style.transform = `translate(${target.offsetLeft}px, ${target.offsetTop}px)`;
        hl.style.opacity = "1";
        shown = true;
        if (still) requestAnimationFrame(() => requestAnimationFrame(() => hl.classList.remove("no-anim")));
      },
      hide() { hl.style.opacity = "0"; shown = false; },
    };
  };

  // ---------- 文件结果的相关度（规则见设计说明「文件搜索的相关度」） ----------
  // 对话框搜索、启动器的文件结果、文件窗口「按相关度」共用。WinUI 由服务排好（Services/Launcher/FileRanking），界面不排。
  // items：{ name, dir 或 path（所在文件夹）, days?（几天前改的）}；remembered(item) 为真的是这个输入以前选过的（搜索记忆），排最前。
  // 返回排好的新数组，每项带 rank: { tier, junk, at }（at 是命中那一处的下标，高亮用）。
  const JUNK = /^(\.|\$)|^(appdata|temp|tmp|node_modules|__pycache__|site-packages|winsxs|system volume information|\$recycle\.bin)$/i;
  const BOUNDARY = /[\s\-_.()[\]{}+@#,，、]/;
  Pane.fileRank = (name, dir, q) => {
    const n = name.toLowerCase(), terms = q.toLowerCase().trim().split(/\s+/).filter(Boolean);
    // 一个词的档：完全相同 4 > 名字开头 3 > 词首（分隔符后面、小写转大写处）2 > 名字中间 1 > 名字里没有（只在路径里）0
    const one = (t) => {
      if (n === t) return [4, 0];
      if (n.startsWith(t)) return [3, 0];
      let first = -1;
      for (let i = n.indexOf(t); i >= 0; i = n.indexOf(t, i + 1)) {
        if (first < 0) first = i;
        const prev = name[i - 1], cur = name[i];
        if (BOUNDARY.test(prev) || (/[a-z]/.test(prev) && /[A-Z]/.test(cur))) return [2, i];
      }
      return first < 0 ? [0, -1] : [1, first];
    };
    const whole = one(q.toLowerCase().trim());
    // 多个词：整串命中就按整串算，否则每个词各算一档、取最低的
    const [tier, at] = whole[0] > 0 || terms.length < 2 ? whole : terms.map(one).reduce((a, b) => (b[0] < a[0] ? b : a));
    const parts = dir.split("\\").filter(Boolean);
    return { tier, at, junk: parts.some((p) => JUNK.test(p)), depth: parts.length };
  };
  // near：当前目录的完整路径（资源管理器或对话框正停在的文件夹），里面的靠前；opened(item) 给 { count, days }：在 Pane 里选过几次、最近一次打开是几天前（issue 126）。
  Pane.rankFiles = (items, q, remembered = () => false, { near = null, opened = () => null } = {}) => {
    const root = near && near.replace(/\\+$/, "").toLowerCase();
    const inside = root && !/^[a-z]:$/.test(root) ? root + "\\" : null;   // 整个磁盘不算当前目录
    const scored = items.map((it, i) => {
      const r = Pane.fileRank(it.name, it.dir ?? it.path, q);
      const extra = Math.max(0, [...it.name].length - [...q.trim()].length);
      const dir = (it.dir ?? it.path).replace(/\\+$/, "").toLowerCase() + "\\";
      const nearby = !inside || !dir.startsWith(inside) ? 0 : dir === inside ? 120 : 80;
      const junk = nearby ? dir.slice(inside.length).split("\\").some((p) => p && JUNK.test(p)) : r.junk;   // 人在杂项目录里时，这个目录本身不算杂项
      const use = opened(it);
      const often = !use ? 0 : (use.days <= 1 ? 40 : use.days <= 7 ? 30 : use.days <= 30 ? 20 : use.days <= 90 ? 10 : 0) + (use.count >= 8 ? 60 : use.count >= 4 ? 40 : use.count >= 2 ? 20 : 0);
      const fresh = it.days == null ? 0 : it.days <= 1 ? 10 : it.days <= 7 ? 6 : it.days <= 30 ? 3 : 0;
      const score = (remembered(it) ? 1000 : 0) + r.tier * 100 - (junk ? 150 : 0) + nearby + often
        - Math.min(r.depth, 10) * 2 - Math.min(extra, 30) * 0.5 + fresh;
      return { it, i, score, rank: r };
    });
    scored.sort((a, b) => b.score - a.score || a.it.name.length - b.it.name.length || a.i - b.i);
    return scored.map((s) => ((s.it.rank = s.rank), s.it));   // 原对象（页面按引用找选中项）
  };
})();
