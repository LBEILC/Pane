// 托盘菜单 <pane-tray-menu>：右键托盘图标弹出的玻璃小菜单。照 WinUI 的 Views/TrayMenuView（宽 264、内边距 6、每项 34、分隔线上下 5）。
//   menu.state = {                       ← 和 WinUI 的 TrayMenuState 一一对应
//     update: "0.1.522" | null,          有更新已下载好：最上面一行说明 +「重启并更新」（主题色）+ 分隔
//     launcher: true, launcherKeys: "Alt+Space",
//     clipboard: true, clipboardKeys: "Alt+V", screenshot: true, screenshotKeys: "Ctrl+F1",
//     timer: true, timerStatus: null | "23:00 关机 · 剩余 42 分钟",   没有定时时是「定时关机…」，有定时时多一项「取消定时」
//     rename: false,                     批量重命名：只在启动器和超级面板都停用时列出
//     gestures: true, paused: false, pauseKeys: "Ctrl+Alt+Shift+W",   暂停时图标换成勾（主题色）
//     items: null | ["launcher", "app-library", "clipboard", "memo", …],   托盘菜单自定义（2026-12-09，设置 › 通用 › 托盘菜单）：
//       给了就按这个顺序只列这些（停用的能力由页面先去掉），keys 取 itemKeys[id]；定时进行中时状态和「取消定时」照样显示，
//       「设置」「退出」总在最后。可选的项：launcher / app-library / clipboard / memo / screenshot / delay / record / timer / rename / pause
//   };
// 选一项触发 invoke 事件（event.detail.id：update / launcher / clipboard / timer / timer-cancel / rename / settings / pause / exit，以及 items 里的各项）。
// 热键很长时按内容放宽，最宽 400（WinUI 同样）。↑↓ 选、Enter 执行（handleKey）。
(() => {
  "use strict";
  class PaneTrayMenu extends HTMLElement {
    constructor() {
      super();
      this._state = { items: null, itemKeys: {}, update: null, launcher: true, launcherKeys: "Alt+Space", clipboard: true, clipboardKeys: "Alt+V", screenshot: true, screenshotKeys: "Ctrl+F1", timer: false, timerStatus: null, rename: false, gestures: true, paused: false, pauseKeys: "" };
      this.sel = -1;
    }
    connectedCallback() {
      this.classList.add("glass", "tray-menu");
      this.setAttribute("role", "menu");
      if (!this.getAttribute("aria-label")) this.setAttribute("aria-label", Pane.t("Tray_Title"));
      this.render();
      if (!this.bound) {
        this.bound = true;
        this.addEventListener("mousemove", (e) => { const el = e.target.closest(".item"); if (el) this.select(this.items().indexOf(el)); });
        this.addEventListener("mouseleave", () => this.select(-1));
        this.addEventListener("click", (e) => { const el = e.target.closest(".item"); if (el) this.invoke(el.dataset.id); });
      }
    }
    get state() { return this._state; }
    set state(v) { this._state = { ...this._state, ...v }; if (this.isConnected) this.render(); }

    render() {
      const s = this._state;
      const keys = (k) => (k ? `<span class="hint">${Pane.keysHtml(k)}</span>` : "");
      const item = (id, icon, label, k = "", extra = "") => `<div class="item${extra}" role="menuitem" data-id="${id}">${Pane.icon(icon)}<span>${Pane.esc(label)}</span>${keys(k)}</div>`;
      let html = "";
      if (s.update) html += `<div class="head">${Pane.esc(Pane.t("Tray_UpdateReady", s.update))}</div>${item("update", "refresh", Pane.t("Tray_RestartUpdate"), "", " accent")}<div class="sep"></div>`;
      if (s.items) {
        const DEF = { launcher: ["search", "Tray_OpenLauncher"], "app-library": ["app", "Tray_OpenAppLibrary"], clipboard: ["clipboard", "Tray_OpenClipboard"], memo: ["note", "Tray_OpenMemo"],
          screenshot: ["scissors", "Screenshot_Title"], delay: ["timer", "Tray_DelayScreenshot"], record: ["record", "Screenshot_Record"], timer: ["timer", "Tray_TimerOpen"],
          rename: ["pencil", "Tray_OpenRename"], pause: ["gesture", "Tray_PauseGestures"] };
        const list = s.items.filter((id) => DEF[id]);
        if (s.timerStatus && !list.includes("timer")) list.push("timer");   // 进行中的状态总会显示
        for (const id of list) {
          const [icon, key] = DEF[id];
          if (id === "timer") { html += item("timer", "timer", s.timerStatus ?? Pane.t(key)); if (s.timerStatus) html += item("timer-cancel", "close", Pane.t("Tray_TimerCancel")); }
          else if (id === "pause") html += item("pause", s.paused ? "check" : icon, Pane.t(key), s.itemKeys[id], s.paused ? " on" : "");
          else html += item(id, icon, Pane.t(key), s.itemKeys[id]);
        }
        html += `<div class="sep"></div>` + item("settings", "gear", Pane.t("Tray_Settings")) + item("exit", "power", Pane.t("Tray_Exit"));
        this.innerHTML = html;
        this.sel = -1;
        return;
      }
      if (s.launcher) html += item("launcher", "search", Pane.t("Tray_OpenLauncher"), s.launcherKeys);
      if (s.clipboard) html += item("clipboard", "clipboard", Pane.t("Tray_OpenClipboard"), s.clipboardKeys);
      if (s.screenshot) html += item("screenshot", "scissors", Pane.t("Screenshot_Title"), s.screenshotKeys);   // 截图能力运行时（2026-11-27）
      if (s.timer) html += item("timer", "timer", s.timerStatus ?? Pane.t("Tray_TimerOpen"));
      if (s.timer && s.timerStatus) html += item("timer-cancel", "close", Pane.t("Tray_TimerCancel"));
      if (s.rename) html += item("rename", "pencil", Pane.t("Tray_OpenRename"));
      html += item("settings", "gear", Pane.t("Tray_Settings"));
      if (s.gestures) html += `<div class="sep"></div>` + item("pause", s.paused ? "check" : "gesture", Pane.t("Tray_PauseGestures"), s.pauseKeys, s.paused ? " on" : "");
      html += `<div class="sep"></div>` + item("exit", "power", Pane.t("Tray_Exit"));
      this.innerHTML = html;
      this.sel = -1;
    }

    items() { return [...this.querySelectorAll(".item")]; }
    select(i) {
      const list = this.items();
      this.sel = i < 0 ? -1 : (i + list.length) % list.length;
      list.forEach((el, k) => el.classList.toggle("sel", k === this.sel));
    }
    invoke(id) { this.dispatchEvent(new CustomEvent("invoke", { bubbles: true, detail: { id } })); }

    handleKey(e) {
      if (e.key === "ArrowDown") this.select(this.sel + 1);
      else if (e.key === "ArrowUp") this.select(this.sel < 0 ? -1 : this.sel - 1);
      else if (e.key === "Enter" && this.sel >= 0) this.invoke(this.items()[this.sel].dataset.id);
      else return false;
      e.preventDefault();
      return true;
    }
  }
  Pane.define("pane-tray-menu", PaneTrayMenu);
})();
