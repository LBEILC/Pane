#pragma once
#include <cstdint>
namespace pane {
// 单按 Win（2026-11-28）：Win 按下到松开之间没有别的键、没有鼠标按下、按下时 Ctrl / Alt / Shift 都没按着，松开那一下算一次。
// 左右 Win 混按、Win+E 这类组合键都不算；自动重复的按下不打断。
// 锁屏（Win+L）、管理员窗口会收走 Win 的松开，钩子看不到：下一次按下先照真实按键状态校正，否则那一次会被当成自动重复、弹出开始菜单（issue 152）。
struct WinTap {
 static constexpr uint32_t RepeatGapMilliseconds=2500;   // 比最长的自动重复起始延迟（筛选键 2 秒）略长
 unsigned held=0; bool clean=false; uint64_t mouseAt=0; uint32_t winAt=0;
 static bool isWin(unsigned vk){return vk==0x5B||vk==0x5C;}
 // 按下事件到达钩子时系统还没记下这一次按下，所以 selfDown=false 说明之前那次已经松开。返回 true = 新的一次按下，不是自动重复。
 bool press(unsigned vk,bool selfDown,bool otherDown,uint32_t time){
  unsigned side=vk==0x5B?1u:2u;
  bool repeat=(held&side)&&selfDown&&time-winAt<=RepeatGapMilliseconds;
  winAt=time;
  if(!repeat)held=otherDown?held&~side:0;
  return !repeat;
 }
 bool feed(unsigned vk,bool down,bool own,uint64_t mouse,bool modifiers){
  if(own){clean=false;return false;}
  if(isWin(vk)){
   unsigned side=vk==0x5B?1u:2u;
   if(down){
    if(!held){clean=!modifiers;mouseAt=mouse;}
    else if(!(held&side))clean=false;
    held|=side;
    return false;
   }
   bool tap=held==side&&clean&&mouse==mouseAt;
   held&=~side;clean=false;
   return tap;
  }
  if(down&&held)clean=false;
  return false;
 }
};
}
