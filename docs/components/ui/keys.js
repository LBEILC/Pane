// 组合键 <pane-keys keys="Ctrl+Enter">：每个键一个键帽，组合键之间画「+」，空格隔开的键并排（「↑ ↓」）。
// on-accent：放在主题色底上时用（白色半透明键帽）。WinUI：Views/Controls/KeyCombo（c:KeyCombo.Text="Ctrl+Enter"）。
//
// 按键提示行 <pane-hints>：底栏「键帽 + 说明」一组组排开，放不下按组整体换行。WinUI：Views/Controls/KeyHints + WrapPanel。
//   <pane-hints>
//     <pane-hint keys="↑ ↓">选择</pane-hint>
//     <pane-hint keys="Shift+Enter" label-key="Clipboard_PlainText"></pane-hint>   ← label-key：从界面文案里取说明
//   </pane-hints>
(() => {
  "use strict";
  // 键名里的「空格」这类用界面文案（Common_SpaceKey），和 WinUI 一致
  const keyName = (k) => (k === "Space" ? Pane.t("Common_SpaceKey") : k);
  Pane.keysHtml = (text, onAccent = false) =>
    `<span class="kcombo${onAccent ? " on-accent" : ""}">` +
    Pane.splitKeys(text).map((k) => (k === "+" ? "<i>+</i>" : k === " " ? "" : `<kbd>${Pane.esc(keyName(k))}</kbd>`)).join("") +
    `</span>`;

  class PaneKeys extends HTMLElement {
    static observedAttributes = ["keys"];
    connectedCallback() { this.render(); }
    attributeChangedCallback() { if (this.isConnected) this.render(); }
    render() { this.innerHTML = Pane.keysHtml(this.getAttribute("keys"), Pane.flag(this, "on-accent")); }
  }

  class PaneHint extends HTMLElement {
    static observedAttributes = ["keys", "label-key"];
    connectedCallback() {
      Pane.whenParsed(() => {
        if (!this.isConnected) return;
        if (!this.hasAttribute("data-label")) this.setAttribute("data-label", this.textContent.trim());
        this.render();
      });
    }
    attributeChangedCallback() { if (this.isConnected && this.hasAttribute("data-label")) this.render(); }
    render() {
      const key = this.getAttribute("label-key");
      const label = key ? Pane.t(key) : this.getAttribute("data-label");
      this.innerHTML = `${Pane.keysHtml(this.getAttribute("keys"))}<span class="hint-label">${Pane.esc(label)}</span>`;
    }
  }

  class PaneHints extends HTMLElement {}

  Pane.define("pane-keys", PaneKeys);
  Pane.define("pane-hint", PaneHint);
  Pane.define("pane-hints", PaneHints);
})();
