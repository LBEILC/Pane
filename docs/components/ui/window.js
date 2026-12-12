// 二级窗口外框 <pane-window>：头 56、主体、操作行（可选）、底 38，外面是磨砂玻璃。
//   <pane-window icon="words" title-key="Module_Words_Name" source="来自剪贴板 · 微信" close-key="Words_CloseHint">
//     <pane-button slot="head" variant="window" icon="check" label-key="Words_SelectAllHint"></pane-button>  ← 头部右边、关闭按钮前面的窗口按钮
//     <div slot="body">…</div>                     ← 主体（超出时自己滚动）
//     <div slot="actions">…</div>                  ← 操作行：左边预览或摘要，右边次要动作 + 一个主按钮（放进 .w2-actions）
//     <div slot="foot">…</div>                     ← 底栏：按键提示、计数（放进 .w2-foot，class="grow" 的元素把后面的推到右边）
//   </pane-window>
// 属性：icon / title（或 title-key）是左上角的窗口种类；source 是种类右边的小字（来源）；close-key 是关闭按钮的提示文字
// （默认「关闭（Ctrl+W）」，分词是「关闭（Esc）」）；no-close 不要关闭按钮。点关闭按钮触发 close 事件。
// 来源要带格式时用 <span slot="source">…</span>；不给 foot 就没有底栏（批量重命名）。
// 窗口本身不定位，宽高和位置由页面给（style 或 CSS）。WinUI：Views/*View.xaml 的头部 Grid、PaneIconButton、底部 Grid。
(() => {
  "use strict";
  class PaneWindow extends HTMLElement {
    static observedAttributes = ["source"];

    connectedCallback() {
      this.classList.add("glass");
      Pane.whenParsed(() => this.init());
    }

    attributeChangedCallback() {
      if (this.built) this.querySelector(":scope > .w2-head > .w2-src").textContent = this.getAttribute("source") ?? "";
    }

    init() {
      if (this.built || !this.isConnected) return;
      this.built = true;
      const take = (slot) => [...this.querySelectorAll(`:scope > [slot="${slot}"]`)];
      const head = take("head"), body = take("body"), actions = take("actions"), foot = take("foot"), source = take("source")[0];

      const titleKey = this.getAttribute("title-key");
      const title = titleKey ? Pane.t(titleKey) : this.getAttribute("title") ?? "";
      const headEl = document.createElement("div");
      headEl.className = "w2-head";
      headEl.innerHTML = `<span class="w2-kind">${Pane.icon(this.getAttribute("icon") ?? "app")}${Pane.esc(title)}</span>` +
        `<span class="w2-src">${Pane.esc(this.getAttribute("source") ?? "")}</span><span class="grow"></span>`;
      // 来源要带格式（批量重命名的「12 个 · D:\照片」前半加粗）时用 slot="source" 的元素，替换掉纯文字的来源
      if (source) { source.removeAttribute("slot"); source.classList.add("w2-src"); headEl.querySelector(".w2-src").replaceWith(source); }
      for (const el of head) { el.removeAttribute("slot"); headEl.append(el); }
      if (!Pane.flag(this, "no-close")) {
        const close = document.createElement("pane-button");
        close.setAttribute("variant", "window");
        close.setAttribute("icon", "close");
        close.setAttribute("label-key", this.getAttribute("close-key") ?? "Common_CloseWindowHint");
        close.addEventListener("click", () => this.dispatchEvent(new CustomEvent("close", { bubbles: true })));
        headEl.append(close);
      }

      const bodyEl = document.createElement("div");
      bodyEl.className = "w2-body";
      for (const el of body) { el.removeAttribute("slot"); bodyEl.append(el); }

      const actionsEl = document.createElement("div");
      actionsEl.className = "w2-actions";
      for (const el of actions) { el.removeAttribute("slot"); actionsEl.append(...(el.tagName === "DIV" && !el.className ? [...el.childNodes] : [el])); }

      const footEl = document.createElement("div");
      footEl.className = "w2-foot";
      for (const el of foot) { el.removeAttribute("slot"); footEl.append(...(el.tagName === "DIV" && !el.className ? [...el.childNodes] : [el])); }

      // 没有底栏的窗口（批量重命名）不留那 38 的一行
      this.classList.toggle("no-foot", !foot.length);
      this.replaceChildren(headEl, bodyEl, actionsEl, ...(foot.length ? [footEl] : []));
    }

    /** 主体、操作行、底栏的容器，页面往里放内容用。 */
    get body() { return this.querySelector(":scope > .w2-body"); }
    get actions() { return this.querySelector(":scope > .w2-actions"); }
    get foot() { return this.querySelector(":scope > .w2-foot"); }
  }
  Pane.define("pane-window", PaneWindow);
})();
