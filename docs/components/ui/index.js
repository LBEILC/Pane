// Pane 原型组件的入口：页面在 <head> 里 tokens.css、style.css 之后引入这一个文件，就能用全部组件。
//   <script src="ui/index.js"></script>
// 按顺序同步加载：图标表、界面文案（真实资源导出的 strings.g.js + 新功能的草稿）、共用工具、各组件的样式和脚本。
// 新加组件：在下面 COMPONENTS 里加名字，放好 ui/<名字>.js 和 ui/<名字>.css；只有样式的（给原生元素加类名）放进 CSS_ONLY。
(() => {
  "use strict";
  const base = document.currentScript.src.replace(/[^/]*$/, "");
  const COMPONENTS = ["highlight", "match", "icon", "keys", "button", "segmented", "toggle", "switch", "slider", "hotkey", "swatch", "field", "tag", "wordchip", "tooltip",
    "window", "scroll-fade", "clipboard", "tray-menu", "rows", "cap", "notes", "notice", "ai-card", "launcher", "files", "pager", "super", "swap", "confirm"];
  const CSS_ONLY = new Set(["highlight", "match", "field"]);
  const css = (file) => document.write(`<link rel="stylesheet" href="${base}${file}">`);
  const js = (file) => document.write(`<script src="${base}${file}"><\/script>`);
  js("../icons/lucide.js");
  js("strings.g.js");
  js("strings.draft.js");
  js("core.js");
  for (const name of COMPONENTS) {
    css(`${name}.css`);
    if (!CSS_ONLY.has(name)) js(`${name}.js`);
  }
})();
