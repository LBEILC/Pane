// 提示条 <pane-notice>：启动器、剪贴板面板最上面的一条，高 40。照 WinUI 的 Views/Controls/NoticeStrip：
//   新版本已下载好：download 图标 +「Pane 0.1.380 已下载完成」+ 次要文字 +「重启并更新」（主按钮）+「忽略」
//   更新后：news 图标 +「已更新到 0.1.380」+ 次要文字 +「查看」+ ×（不再提示）
// 只能用鼠标点：按钮都不进 Tab 顺序，Enter 照旧给列表。
//   notice.notice = { kind: "ready" | "updated", version: "0.1.380", detail: "新增 3 项、修复 2 项" } | null（收起）
// 事件：primary（重启并更新 / 查看）、dismiss（忽略 / ×），detail 是当前这条提示。
// 启动器、剪贴板组件有同名的 notice 属性，直接设那边的就行。
(() => {
  "use strict";
  class PaneNotice extends HTMLElement {
    connectedCallback() {
      if (!this.bound) {
        this.bound = true;
        this.addEventListener("click", (e) => {
          const b = e.target.closest("[data-a]");
          if (!b || !this._notice) return;
          const a = b.dataset.a;
          // 「查看」也算 primary（WinUI：更新后那条的次要按钮触发 Primary）
          this.dispatchEvent(new CustomEvent(a === "primary" || (a === "quiet" && this._notice.kind === "updated") ? "primary" : "dismiss", { bubbles: true, detail: this._notice }));
        });
      }
      this.render();
    }
    get notice() { return this._notice ?? null; }
    set notice(n) { this._notice = n || null; if (this.isConnected) this.render(); }

    render() {
      const n = this._notice;
      this.hidden = !n;
      if (!n) { this.innerHTML = ""; return; }
      const ready = n.kind === "ready";
      const t = Pane.t;
      this.innerHTML = `${Pane.icon(ready ? "download" : "news")}` +
        `<span class="ns-text"><b>${Pane.esc(t(ready ? "Notice_UpdateReady" : "Notice_Updated", n.version))}</b><span>${Pane.esc(n.detail ?? "")}</span></span>` +
        (ready ? `<button type="button" tabindex="-1" class="ns-primary" data-a="primary">${Pane.esc(t("Update_RestartAndUpdate"))}</button>` : "") +
        `<button type="button" tabindex="-1" class="ns-quiet" data-a="quiet">${Pane.esc(t(ready ? "Notice_Ignore" : "Notice_View"))}</button>` +
        (ready ? "" : `<button type="button" tabindex="-1" class="ns-close" data-a="close" title="${Pane.esc(t("Notice_Dismiss"))}">${Pane.icon("close")}</button>`);
    }
  }
  Pane.define("pane-notice", PaneNotice);
})();
