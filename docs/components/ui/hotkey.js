// 热键框 <pane-hotkey>（WinUI：Views/Controls/HotkeyBox）。
//   <pane-hotkey keys="Alt+Space" double-tap></pane-hotkey>
//   平时是一串键帽（键之间「+」，sm 字 text-2）；还没录过（keys 空）写「点击此处后按下按键」。
//   点一下（或 Enter / 空格）进入录制：描边换成 2px 主题色光环，写「按下新的组合键…」；按下组合键即保存，Esc 或失焦取消。
//   restricted：全局动作可在松开时录入受限功能键。bare：面板或发送按键动作允许单键。
//   double-tap：也能录「干净地连按两下同一个修饰键」（启动器、剪贴板热键），显示成「左 Ctrl」键帽后跟「×2」。
//   el.validate = (keys) => 拒绝原因 | null（拒绝时原因写在框里，留在录制状态）；保存后 keys 属性更新，发 change（detail.keys）。
//   键名写法同 WinUI HotkeyBox.Names：Ctrl、Alt、Shift、Win，字母大写，Space、Tab、PgUp、←↑→↓……
(() => {
  "use strict";
  const TAP_GAP = 500;   // 两下之间最多隔多久（毫秒），同 WinUI
  const NAMED = { " ": "Space", Tab: "Tab", Enter: "Enter", Backspace: "Backspace", Delete: "Delete", Insert: "Insert", Home: "Home", End: "End",
    PageUp: "PgUp", PageDown: "PgDn", ArrowLeft: "←", ArrowUp: "↑", ArrowRight: "→", ArrowDown: "↓" };
  const mouseButtons = { 1: "MouseMiddle", 3: "MouseBack", 4: "MouseForward" };
  const display = key => Object.values(mouseButtons).includes(key) ? Pane.t("Settings_Hotkey_" + key) : key;
  const MODS = { Control: "Ctrl", Alt: "Alt", Shift: "Shift" };
  const sideName = (code) => {
    const m = /^(Control|Alt|Shift)(Left|Right)$/.exec(code);
    return m ? Pane.t(m[2] === "Left" ? "Common_LeftKey" : "Common_RightKey", MODS[m[1]]) : null;
  };
  const keyName = (e) => {
    if (NAMED[e.key]) return NAMED[e.key];
    if (/^F\d{1,2}$/.test(e.key)) return e.key;
    if (/^Key[A-Z]$/.test(e.code)) return e.code.slice(3);
    if (/^Digit\d$/.test(e.code)) return e.code.slice(5);
    return e.key.length === 1 ? e.key.toUpperCase() : e.key;
  };

  class PaneHotkey extends HTMLElement {
    static observedAttributes = ["keys"];
    connectedCallback() {
      if (this.built) return;
      this.built = true;
      this.tabIndex = 0;
      this.setAttribute("role", "button");
      this.addEventListener("click", e => { if (e.button === 0 && !this.recording) this.start(); });
      this.addEventListener("pointerdown", e => {
        const key = mouseButtons[e.button];
        if (!this.recording || !this.hasAttribute("restricted") || e.pointerType !== "mouse" || !key) return;
        e.preventDefault();
        e.stopPropagation();
        this.clearCandidate();
        try { this.setPointerCapture(e.pointerId); } catch { this.stop(); return; }
        this.mouse = { id: e.pointerId, button: e.button };
        if (e.ctrlKey || e.altKey || e.shiftKey || e.metaKey) this.message(Pane.t("Settings_Hotkey_Invalid"));
        else this.preview(key);
      });
      this.addEventListener("pointerup", e => {
        if (this.mouse?.id !== e.pointerId || this.mouse.button !== e.button) return;
        e.preventDefault();
        e.stopPropagation();
        const next = this.pending;
        this.clearCandidate();
        if (next && !(e.ctrlKey || e.altKey || e.shiftKey || e.metaKey)) this.commit(next);
      });
      this.addEventListener("auxclick", e => { if (this.auxButton === e.button) { e.preventDefault(); e.stopPropagation(); this.auxButton = null; } });
      this.addEventListener("pointerdown", e => { this.auxButton = this.mouse?.button ?? null; });
      for (const name of ["pointercancel", "lostpointercapture"]) this.addEventListener(name, e => {
        if (this.mouse?.id === e.pointerId) this.stop();
      });
      this.addEventListener("keydown", (e) => this.onKeyDown(e));
      this.addEventListener("keyup", (e) => this.onKeyUp(e));
      this.addEventListener("blur", () => { if (this.recording) this.stop(); });
      this.show();
    }
    disconnectedCallback() { if (this.recording) this.stop(); }
    attributeChangedCallback() { if (this.built && !this.recording) this.show(); }
    get keys() { return this.getAttribute("keys") || ""; }
    set keys(v) { this.setAttribute("keys", v || ""); }

    start() {
      this.pending = null;
      this.recording = true;
      this.tap = null;
      this.classList.add("recording");
      this.message(Pane.t(this.hasAttribute("restricted") ? "Settings_Hotkey_RestrictedHint" : this.hasAttribute("bare") ? "Common_RecordKey" : this.hasAttribute("double-tap") ? "Common_RecordHotkeyOrDoubleTap" : "Common_RecordHotkey"));
      this.focus({ preventScroll: true });
      this.dispatchEvent(new CustomEvent("recording", { bubbles: true, detail: { on: true } }));   // 宿主据此暂停全局热键
    }
    clearCandidate() {
      const mouse = this.mouse;
      this.mouse = null;
      if (mouse && this.hasPointerCapture(mouse.id)) this.releasePointerCapture(mouse.id);
      this.pending = null;
      this.warning?.remove();
      this.warning = null;
    }
    stop() {
      this.clearCandidate();
      this.recording = false;
      this.classList.remove("recording");
      this.show();
      this.dispatchEvent(new CustomEvent("recording", { bubbles: true, detail: { on: false } }));
    }
    commit(keys) {
      const reason = this.validate?.(keys);
      if (reason) { this.message(reason); return; }
      this.keys = keys;
      this.stop();
      this.dispatchEvent(new CustomEvent("change", { bubbles: true, detail: { keys } }));
    }

    onKeyDown(e) {
      if (!this.recording) { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); this.start(); } return; }
      e.preventDefault();
      e.stopPropagation();
      if (e.key === "Escape") { this.stop(); return; }
      if (this.hasAttribute("restricted") && e.repeat) return;
      if (this.mouse) { this.pending = null; this.message(Pane.t("Settings_Hotkey_Invalid")); return; }
      this.clearCandidate();
      if (MODS[e.key] || e.key === "Meta") {
        // 连按两下：按下 → 松开 → 按下 → 松开，同一个键（分左右）、中间没有别的键
        if (!this.hasAttribute("double-tap") || e.repeat || e.key === "Meta") return;
        const now = performance.now();
        if (this.tap?.stage === 2 && this.tap.code === e.code && now - this.tap.at <= TAP_GAP) this.tap = { stage: 3, code: e.code, at: now };
        else this.tap = { stage: 1, code: e.code, at: now };
        return;
      }
      this.tap = null;
      const mods = [e.ctrlKey && "Ctrl", e.altKey && "Alt", e.shiftKey && "Shift", e.metaKey && "Win"].filter(Boolean);
      if (!mods.length && this.hasAttribute("restricted")) {
        if (!/^F(?:[1-9]|10|11|1[3-9]|2[0-4])$/.test(e.key)) {
          this.message(Pane.t(e.key === "F12" ? "Settings_Hotkey_ReservedF12" : "Settings_Hotkey_Invalid"));
          return;
        }
        if (e.repeat) return;
        this.preview(e.key);
        return;
      }
      if (!mods.length && !this.hasAttribute("bare")) { this.message(Pane.t("Common_ModifierRequired")); return; }
      this.commit([...mods, keyName(e)].join("+"));
    }
    preview(key) {
      const problem = this.validate?.(key);
      if (problem) { this.message(problem); return; }
      this.pending = key;
      this.message(display(key));
      const row = this.closest("pane-row,pane-list-row")?.querySelector(".srow-text,.lrow-text");
      this.warning = document.createElement("span");
      this.warning.className = "srow-desc";
      this.warning.textContent = Pane.t("Settings_Hotkey_GlobalRisk") +
        (this.mouse ? " " + Pane.t("Settings_Hotkey_MouseRisk") : "");
      (row || this).append(this.warning);
    }
    onKeyUp(e) {
      if (this.recording && this.pending === e.key) {
        e.preventDefault();
        e.stopPropagation();
        this.pending = null;
        this.commit(e.key);
        return;
      }
      if (!this.recording || !this.tap || !(MODS[e.key])) return;
      e.preventDefault();
      if (e.code !== this.tap.code) { this.tap = null; return; }
      if (this.tap.stage === 1) { this.tap = { stage: 2, code: e.code, at: performance.now() }; return; }
      if (this.tap.stage === 3) { const name = sideName(e.code); this.tap = null; if (name) this.commit(`${name} ×2`); }
    }

    message(text) { this.innerHTML = `<span class="hk-msg">${Pane.esc(text)}</span>`; }
    show() {
      const k = this.keys;
      if (!k) { this.message(Pane.t("Common_ClickToRecord")); return; }
      // 双击：「左 Ctrl」一个键帽，后面「×2」是普通文字
      const twice = /^(.+) ×2$/.exec(k);
      if (twice) { this.innerHTML = `<kbd>${Pane.esc(twice[1])}</kbd><span class="hk-msg">×2</span>`; return; }
      this.innerHTML = k.split("+").map((x) => `<kbd>${Pane.esc(x === "Space" ? Pane.t("Common_SpaceKey") : display(x))}</kbd>`).join(`<span class="hk-msg">+</span>`);
    }
  }
  Pane.define("pane-hotkey", PaneHotkey);
})();
