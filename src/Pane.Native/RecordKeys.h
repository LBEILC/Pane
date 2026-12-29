#pragma once
#include <array>
namespace pane {
// 录入快捷键时临时接管 Win 组合键（issue 148）：Win+D、Win+K 这类系统已占用的组合键在到达窗口之前就被系统拿走，只能在低级钩子里截下。
// Win 的按下也不交给系统，所以录入时不会弹开始菜单、不会切桌面；没按着 Win 的键全部放行，仍由录入框自己处理。
// 吞过按下的键必须连同它的松开一起吞掉：录完（ending）后等这些键都松开，pending 才变成 false、钩子才能卸。
struct RecordKeys {
 struct Result { bool swallow=false; unsigned chord=0; };
 std::array<bool,256> eaten{};
 bool left=false,right=false,ending=false;
 static bool isWin(unsigned vk){return vk==0x5B||vk==0x5C;}
 static bool isModifier(unsigned vk){return (vk>=0x10&&vk<=0x12)||(vk>=0xA0&&vk<=0xA5);}
 bool pending()const{for(bool key:eaten)if(key)return true;return false;}
 void begin(bool leftDown,bool rightDown){ending=false;left=leftDown||eaten[0x5B];right=rightDown||eaten[0x5C];}
 // systemDown：这次事件之前，系统认为这个键按着（开始录入前就按下的 Win，要把松开还给系统）。
 Result feed(unsigned vk,bool down,bool systemDown){
  if(vk>=eaten.size())return {};
  bool mine=eaten[vk];
  if(isWin(vk)){
   bool& held=vk==0x5B?left:right;
   held=down;
   if(down)eaten[vk]=mine||(!ending&&!systemDown);
   else eaten[vk]=false;
   return {down?eaten[vk]:mine};
  }
  if(!down){eaten[vk]=false;return {mine};}
  if(mine)return {true};
  if(!(left||right)||isModifier(vk))return {};
  // 录完后 Win 还没松开时，后面的键系统看来没有 Win，放行会变成单独打字。
  if(ending&&!eaten[0x5B]&&!eaten[0x5C])return {};
  eaten[vk]=true;
  return {true,ending?0u:vk};
 }
};
}
