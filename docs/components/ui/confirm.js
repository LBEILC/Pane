// Agent 确认面板 <pane-confirm>（任务 200 7.7）。照 WinUI 的 Views/AgentConfirmView（宿主 App.AgentConfirm.cs）：
//   Agent 通过 pane 用到设为「用前确认」的密钥时弹出；工作区右下角、不抢焦点（同定时关机的到点前提醒），一次只弹一个。
//   头：盾牌 +「claude.exe 请求使用密钥」（删除 / 覆盖 / 测试各有说法）+ ×；命令行（pane secret run · python.exe）；
//   密钥列表（锁图块 + 名称 / 服务名 · hint，最多露 4 行，更多时再露半行、滚动）；底：共 N 个密钥（超过 4 个时）· 剩余秒数 · 另有 N 个请求等待确认；
//   按钮：拒绝（左）| 总是允许、允许一次（主按钮，右）。删除没有「总是允许」。
// 按钮都不进 Tab 顺序：元素自己拿键盘焦点（tabindex=0），被点过之后 Esc = 取消；Enter / 空格不会误点「允许」。
//   el.request = { command: "secret run", caller: "claude.exe", chain: ["bash.exe", "node.exe", "claude.exe"], program: "python.exe",
//                  secrets: [{ name, service, hint }], deadline: 毫秒时间戳 }
//   el.waiting = 2（排在后面还在等的请求数；0 不显示）
// 事件 choose：detail = "once" | "always" | "deny" | "cancel"（× 或 Esc）| "timeout"（到期限）。只发一次，之后由页面收起。
(() => {
  "use strict";
  const TITLE = { "secret remove": "AgentConfirm_RemoveTitle", "secret add": "AgentConfirm_ReplaceTitle", "secret test": "AgentConfirm_TestTitle" };

  class PaneConfirm extends HTMLElement {
    connectedCallback() {
      if (!this.bound) {
        this.bound = true;
        this.tabIndex = 0;
        this.addEventListener("click", (e) => {
          const b = e.target.closest("[data-a]");
          if (b) this.choose(b.dataset.a);
        });
        this.addEventListener("keydown", (e) => { if (e.key === "Escape") { e.preventDefault(); this.choose("cancel"); } });
      }
      this.render();
      this.start();
    }
    disconnectedCallback() { clearInterval(this.timer); this.timer = 0; }

    get request() { return this._request ?? null; }
    set request(r) { this._request = r || null; this.chosen = false; if (this.isConnected) { this.render(); this.start(); } }
    get waiting() { return this._waiting ?? 0; }
    set waiting(n) { this._waiting = Math.max(0, n | 0); this.foot(); }

    start() {
      clearInterval(this.timer);
      this.timer = this._request ? setInterval(() => this.tick(), 250) : 0;
    }
    tick() {
      if (!this._request || this.chosen) return;
      if (this._request.deadline <= Date.now()) { this.choose("timeout"); return; }
      this.foot();
    }
    choose(choice) {
      if (this.chosen || !this._request) return;
      this.chosen = true;
      clearInterval(this.timer);
      this.dispatchEvent(new CustomEvent("choose", { bubbles: true, detail: choice }));
    }

    foot() {
      const f = this.querySelector(".cf-foot");
      if (!f || !this._request) return;
      const left = Math.max(0, Math.ceil((this._request.deadline - Date.now()) / 1000));
      const total = this._request.secrets?.length ?? 0;
      f.textContent = (total > 4 ? Pane.t("AgentConfirm_Total", total) + " · " : "") + Pane.t("AgentConfirm_Left", left) + (this.waiting > 0 ? " · " + Pane.t("AgentConfirm_Queued", this.waiting) : "");
    }

    render() {
      const r = this._request;
      if (!r) { this.innerHTML = ""; return; }
      const t = Pane.t, esc = Pane.esc;
      const caller = r.caller?.trim() || "unknown";
      const rows = (r.secrets ?? []).map((s) =>
        `<div class="cf-row"><span class="cf-tile">${Pane.icon("lock")}</span><span class="cf-text"><b>${esc(s.name)}</b>` +
        `<span>${s.service ? esc(s.service) + " · " : ""}<code>${esc(s.hint)}</code></span></span></div>`).join("");
      const n = r.secrets?.length ?? 1;
      this.style.setProperty("--cf-list", Math.min(4, Math.max(1, n)) * 44 - 4 + (n > 4 ? 24 : 0) + "px");
      this.innerHTML =
        `<div class="cf-head">${Pane.icon("shield")}<span class="cf-title" title="${esc((r.chain ?? []).join(" ← "))}">${esc(t(TITLE[r.command] ?? "AgentConfirm_UseTitle", caller))}</span>` +
        `<button type="button" tabindex="-1" class="wbtn xs" data-a="cancel" title="${esc(t("Common_Close"))}">${Pane.icon("close")}</button></div>` +
        `<div class="cf-cmd">pane ${esc(r.command)}${r.program ? " · " + esc(r.program) : ""}</div>` +
        `<div class="cf-list">${rows}</div>` +
        `<div class="cf-foot"></div>` +
        `<div class="cf-btns"><button type="button" tabindex="-1" class="btn inline" data-a="deny">${esc(t("AgentConfirm_Deny"))}</button><span class="cf-gap"></span>` +
        (r.command === "secret remove" ? "" : `<button type="button" tabindex="-1" class="btn inline" data-a="always" title="${esc(t("AgentConfirm_AlwaysAllowTip"))}">${esc(t("AgentConfirm_AlwaysAllow"))}</button>`) +
        `<button type="button" tabindex="-1" class="btn-primary sm" data-a="once">${esc(t("AgentConfirm_AllowOnce"))}</button></div>`;
      this.foot();
    }
  }
  Pane.define("pane-confirm", PaneConfirm);
})();
