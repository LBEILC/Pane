// 按钮 <pane-button variant="…">文字</pane-button>：元素自己就是按钮（role=button，Enter / 空格触发 click）。
//   variant="primary"  主按钮：主题色实心胶囊，一处只放一个。默认是窗口里的 md（32 高、字号 sm）；size="lg" 是引导页、卸载这类整页大按钮（40 高）；size="sm" 是提醒卡片上的小号（28 高）。
//   variant="chip"     胶囊按钮：窗口和面板里的次要动作（交给启动器、存为预设）。
//   variant="text"     文字按钮：设置页这类的普通按钮（圆角 = 控件圆角）。
//   variant="icon"     图标按钮（28）：面板里的小图标操作，只放图标，文字进 title。
//   variant="window"   窗口按钮（32）：二级窗口头部的固定、关闭；size="xs"（24）是行内删一条、移出一项。
//   variant="mini"     最小的行内图标按钮（22）：消息下面的复制、重来。
// 其他属性：icon="图标名"；keys="Enter"（主按钮上写成 70% 小字，胶囊 / 文字按钮上画组合键键帽）；
// label-key="Common_Copy"（从界面文案取字）；danger；pressed（开着的状态）；disabled；
// chevron：文字后面带一个 12 的向下箭头（text-3），expanded 时转 180°（批量重命名的「预设 ▾」，WinUI PresetButton）。
// 文字按钮另有 strong（对话框的确认：中性深色底）和 fill（在 .btn-row 里平分一行）。
// WinUI 对应见 ui/button.css 开头。
(() => {
  "use strict";
  const CLASS = { primary: "btn-primary", chip: "chipbtn", text: "btn inline", icon: "icon-btn", window: "wbtn", mini: "mini" };
  const ICON_SIZE = { primary: 15, chip: 14, text: 15, icon: 15, window: 16, mini: 14 };

  class PaneButton extends HTMLElement {
    static observedAttributes = ["variant", "size", "icon", "keys", "label-key", "danger", "pressed", "disabled", "strong", "fill", "expanded"];

    // 类名在元素一出现时就挂上：等到解析完才挂的话，背景色会从透明走一次过渡（页面在后台时还会卡在起点）
    connectedCallback() { this.applyClass(); Pane.whenParsed(() => this.init()); }

    applyClass() {
      const variant = this.getAttribute("variant") ?? "text";
      const size = this.getAttribute("size");
      // 页面或组件自己加的类名（如 class="sp-copy"）记下来一直保留，只替换按钮自己的那几个
      if (this.ownClass === undefined) this.ownClass = this.getAttribute("class") ?? "";
      this.className = [
        this.ownClass,
        CLASS[variant] ?? CLASS.text,
        variant === "primary" ? (size === "lg" ? "lg" : size === "sm" ? "sm" : "md-window") : "",
        variant === "window" && size === "xs" ? "xs" : "",
        Pane.flag(this, "danger") ? "danger" : "",
        variant === "text" && Pane.flag(this, "strong") ? "primary" : "",
      ].filter(Boolean).join(" ");
      // 文字按钮 fill：在 .btn-row 里平分一行（对话框的「取消 / 确定」），不是行尾那种紧凑的 inline
      if (variant === "text" && Pane.flag(this, "fill")) this.classList.remove("inline");
    }

    init() {
      if (!this.isConnected) return;
      if (!this.hasAttribute("data-label")) this.setAttribute("data-label", this.textContent.trim());
      if (!this.hasAttribute("role")) this.setAttribute("role", "button");
      if (!this.bound) {
        this.bound = true;
        this.addEventListener("keydown", (e) => {
          if ((e.key === "Enter" || e.key === " ") && e.target === this) { e.preventDefault(); this.click(); }
        });
      }
      this.render();
    }

    attributeChangedCallback() { if (this.isConnected && this.hasAttribute("data-label")) this.render(); }

    render() {
      const variant = this.getAttribute("variant") ?? "text";
      const disabled = Pane.flag(this, "disabled");
      this.applyClass();
      this.tabIndex = disabled ? -1 : 0;
      this.setAttribute("aria-disabled", String(disabled));
      if (this.hasAttribute("pressed")) this.setAttribute("aria-pressed", String(Pane.flag(this, "pressed")));
      if (this.hasAttribute("chevron")) this.setAttribute("aria-expanded", String(this.hasAttribute("expanded")));

      const labelKey = this.getAttribute("label-key");
      const label = labelKey ? Pane.t(labelKey) : this.getAttribute("data-label");
      const icon = this.getAttribute("icon");
      const keys = this.getAttribute("keys");
      const iconOnly = ["icon", "window", "mini"].includes(variant);
      if (iconOnly && label && !this.title) this.title = label;

      let html = icon ? Pane.icon(icon, ICON_SIZE[variant]) : "";
      if (!iconOnly && label) html += `<span>${Pane.esc(label)}</span>`;
      if (keys && variant === "primary") html += `<span class="key-text">${Pane.esc(keys)}</span>`;
      else if (keys && !iconOnly) html += Pane.keysHtml(keys);
      if (this.hasAttribute("chevron")) html += `<span class="chev">${Pane.icon("chev-d")}</span>`;
      this.innerHTML = html;
    }
  }

  Pane.define("pane-button", PaneButton);
})();
