// 更新说明 <pane-notes>（WinUI：SettingsView.About.cs 的 NotesBlock、NoteLine）：设置 → 关于 的「更新内容」和「更新日志」共用。
//   const n = document.createElement("pane-notes");
//   n.notes = { items: [{ kind: "new" | "improved" | "fixed", text }] };   ← 按 新增 / 改进 / 修复 分组，空的组不显示
//   n.limit = 8;                                                          ← 多出来的收成「还有 N 条」按钮，点了发 more 事件（页面再把 limit 放开）
// 组间 12；小标题图标 13 + xs 半粗 text-2；条目间 5：圆点（sm text-3）+ 正文（sm text-1、行高 21，可选中复制），列间 8。
(() => {
  "use strict";
  const KINDS = [["new", "plus", "Update_KindNew"], ["improved", "improve", "Update_KindImproved"], ["fixed", "fix", "Update_KindFixed"]];

  // 「新增 3 项、修复 2 项」（更新日志的版本行、提示条共用，WinUI Summary）
  Pane.notesSummary = (notes) => KINDS.map(([k, , key]) => [Pane.t(key), notes.items.filter((i) => i.kind === k).length])
    .filter(([, n]) => n > 0).map(([label, n]) => Pane.t("Update_KindCount", label, n)).join(Pane.t("Update_SummarySeparator"));

  class PaneNotes extends HTMLElement {
    get notes() { return this._notes; }
    set notes(v) { this._notes = v; this.render(); }
    get limit() { return this._limit ?? Infinity; }
    set limit(v) { this._limit = v; this.render(); }
    connectedCallback() { this.render(); }
    render() {
      if (!this._notes || !this.isConnected) return;
      const items = this._notes.items || [];
      let shown = 0, html = "";
      for (const [kind, icon, key] of KINDS) {
        const list = items.filter((i) => i.kind === kind);
        if (!list.length || shown >= this.limit) continue;
        const take = list.slice(0, this.limit - shown);
        shown += take.length;
        html += `<section><h5>${Pane.icon(icon)}${Pane.esc(Pane.t(key))}</h5>` +
          take.map((i) => `<div class="note-line"><span>•</span><span>${Pane.esc(i.text)}</span></div>`).join("") + `</section>`;
      }
      if (items.length > shown) {
        html += `<pane-button class="notes-more" icon="chev-d">${Pane.esc(Pane.t("Update_MoreItems", items.length - shown))}</pane-button>`;
      }
      this.innerHTML = html;
      this.querySelector(".notes-more")?.addEventListener("click", () => this.dispatchEvent(new CustomEvent("more", { bubbles: true })));
    }
  }
  Pane.define("pane-notes", PaneNotes);
})();
