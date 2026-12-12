// AI 结果卡片 <pane-ai-card>：启动器和超级面板共用。照 WinUI 的 Views/Controls/AiCard：
// 标题行（图标 16 + 动作名 + 右侧模型）→ 原文（可选，左边竖线，最多三行）→ 逐字出现的结果（带闪烁光标）→ 快捷键提示。
// 第一个字回来之前，结果的第一行显示等待状态（三个依次亮起的点 +「正在等回复」）；另有「出错 / 没配置」状态。
//
//   card.start({ title: "翻译", icon: "translate", model: "gpt-4o-mini", source: "原文…", compact: false,
//                hints: [["Enter", "粘贴"], ["Ctrl+C", "复制"], ["Esc", "返回"]] });
//   card.stream("结果文字", { wait: 500 })   演示用：先等 wait 毫秒（等待状态），再两个字两个字地出来；返回 Promise
//   card.problem("还没有配置 AI 服务", "前往设置")   出错 / 没配置：写明原因 + 一个按钮（点了触发 problem 事件）
//   card.cancel()；card.result（已出来的文字）；card.done
// compact：超级面板用小号（结果 14、行高 24、没有最小高度）；启动器用 16、行高 27、最少两行高。
(() => {
  "use strict";
  class PaneAiCard extends HTMLElement {
    connectedCallback() {
      this.classList.add("ai-card");
      if (this.built) return;
      this.built = true;
      this.innerHTML = `
        <div class="ai-head"><span class="ai-icon"></span><b class="ai-title"></b><span class="ai-model"></span></div>
        <div class="ai-src" hidden></div>
        <div class="ai-body">
          <div class="ai-out"></div>
          <div class="ai-wait" hidden><span class="ai-dots"><i></i><i></i><i></i></span><span>${Pane.esc(Pane.t("Ai_Card_Waiting"))}</span></div>
        </div>
        <div class="ai-problem" hidden><div class="ai-problem-text"></div><pane-button variant="text" class="ai-problem-btn"></pane-button></div>
        <pane-hints class="ai-foot"></pane-hints>`;
      this.querySelector(".ai-problem-btn").addEventListener("click", () => this.dispatchEvent(new CustomEvent("problem", { bubbles: true })));
    }

    start({ title, icon = "ai", model = "", source = "", compact = false, hints = [] } = {}) {
      this.cancel();
      this.classList.toggle("compact", compact);
      this.querySelector(".ai-icon").innerHTML = Pane.icon(icon);
      this.querySelector(".ai-title").textContent = title;
      this.querySelector(".ai-model").textContent = model;
      const src = this.querySelector(".ai-src");
      src.hidden = !source;
      src.textContent = source || "";
      this.querySelector(".ai-foot").innerHTML = hints.map(([k, label]) => `<pane-hint keys="${Pane.esc(k)}">${Pane.esc(label)}</pane-hint>`).join("");
      this.querySelector(".ai-problem").hidden = true;
      this.out.hidden = false;
      this.out.textContent = "";
      this.result = "";
      this.done = false;
    }

    get out() { return this.querySelector(".ai-out"); }

    stream(text, { wait = 500, step = 2, interval = 28 } = {}) {
      this.cancel();
      const chars = [...text];
      let n = 0;
      this.out.textContent = "";
      this.querySelector(".ai-wait").hidden = false;
      this.out.classList.add("streaming");
      return new Promise((resolve) => {
        this.waitTimer = setTimeout(() => {
          this.querySelector(".ai-wait").hidden = true;
          this.timer = setInterval(() => {
            n = Math.min(chars.length, n + step);
            this.result = chars.slice(0, n).join("");
            this.out.textContent = this.result;
            if (n >= chars.length) {
              this.cancel();
              this.done = true;
              resolve(this.result);
            }
          }, interval);
        }, wait);
      });
    }

    problem(text, action) {
      this.cancel();
      this.out.hidden = true;
      this.querySelector(".ai-problem").hidden = false;
      this.querySelector(".ai-problem-text").textContent = text;
      const btn = this.querySelector(".ai-problem-btn");
      btn.hidden = !action;
      btn.setAttribute("data-label", action || "");
      btn.render?.();
    }

    cancel() {
      clearTimeout(this.waitTimer);
      clearInterval(this.timer);
      this.waitTimer = this.timer = 0;
      if (this.isConnected && this.built) {
        this.querySelector(".ai-wait").hidden = true;
        this.out.classList.remove("streaming");
      }
    }
  }
  Pane.define("pane-ai-card", PaneAiCard);
})();
