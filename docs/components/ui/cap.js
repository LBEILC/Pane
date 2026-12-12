// 能力卡片 <pane-cap>（WinUI：SettingsView.Modules.cs 的 CapCard、CapLine）：设置 →「能力」页，一张卡一块能力。
//   <div class="caps">                                   ← 两列网格，卡片间距 12
//     <pane-cap icon="launcher" name="启动器" desc="一句话说明" mod="launcher" on>
//       <p class="cap-line" data-icon="link">和 AI 一起用：直接翻译、问 AI</p>     ← 搭配用法，0～2 行
//       <p class="cap-line warn" data-icon="warn">鼠标钩子启动失败</p>            ← 出错 / 待重启 / 停用确认才有
//       <div class="cap-btns">…</div>                                             ← 行内按钮（立即重启、停用并恢复 / 取消）
//     </pane-cap>
//   </div>
//   头部：图标块 32（选中底 + 描边、圆角 control、图形 17）+ 名字（md 半粗）+ 开关（<pane-switch data-mod="…">，点它由页面处理）；
//   停用（没有 on）时图标块 0.4、名字变成 text-2，内容照常可读。
(() => {
  "use strict";
  class PaneCap extends HTMLElement {
    connectedCallback() {
      if (this.built) return;
      this.built = true;
      const lines = [...this.children];
      const name = this.getAttribute("name") || "";
      const on = this.hasAttribute("on");
      const mod = this.getAttribute("mod");
      this.innerHTML = `<div class="cap-head"><div class="cap-ic">${Pane.icon(this.getAttribute("icon"))}</div><div class="cap-name">${Pane.esc(name)}</div>` +
        `<pane-switch${mod ? ` data-mod="${Pane.esc(mod)}"` : ""}${on ? " checked" : ""} label="${Pane.esc(Pane.t("Module_Enable", name))}"></pane-switch></div>` +
        `<p class="cap-desc">${Pane.esc(this.getAttribute("desc") || "")}</p>`;
      for (const l of lines) {
        if (l.classList.contains("cap-line") && l.dataset.icon) l.insertAdjacentHTML("afterbegin", Pane.icon(l.dataset.icon));
        this.append(l);
      }
    }
    // 开关拨动后页面直接改这个，不用整张重画
    get on() { return this.hasAttribute("on"); }
    set on(v) { this.toggleAttribute("on", !!v); }
  }
  Pane.define("pane-cap", PaneCap);
})();
