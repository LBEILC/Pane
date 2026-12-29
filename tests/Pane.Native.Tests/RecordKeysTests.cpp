// 录入快捷键时截下 Win 组合键（issue 148）。不挂真钩子、不发真输入。
#include <iostream>
#include <stdexcept>
#define NOMINMAX
#include <windows.h>
#include "../../src/Pane.Native/ProcessErrorMode.h"
bool systemKeys[256]{},allow=true;int installs=0,removes=0;
HHOOK testInstall(int,HOOKPROC,HMODULE,DWORD){if(!allow){SetLastError(ERROR_ACCESS_DENIED);return nullptr;}installs++;return reinterpret_cast<HHOOK>(1);}
BOOL testUnhook(HHOOK){removes++;return TRUE;}
LRESULT testNext(HHOOK,int,WPARAM,LPARAM){return 12345;}
SHORT testKeyState(int vk){return systemKeys[vk]?static_cast<SHORT>(0x8000):0;}
#define CallNextHookEx testNext
#define GetAsyncKeyState testKeyState
#define SetWindowsHookExW testInstall
#define UnhookWindowsHookEx testUnhook
#include "../../src/Pane.Native/RecordKeys.cpp"
#undef UnhookWindowsHookEx
#undef SetWindowsHookExW
#undef GetAsyncKeyState
#undef CallNextHookEx
int checks=0;
void check(bool value,const char* name){++checks;if(!value)throw std::runtime_error(name);}
unsigned chords=0,lastModifiers=0,lastKey=0;
void __stdcall record(unsigned modifiers,unsigned key){chords++;lastModifiers=modifiers;lastKey=key;}
// 放行的键才会改变系统记下的状态
bool feed(unsigned vk,bool press,ULONG_PTR tag=0){
 KBDLLHOOKSTRUCT e{};e.vkCode=vk;e.dwExtraInfo=tag;
 bool passed=recordkeys::keyboard(0,press?WM_KEYDOWN:WM_KEYUP,reinterpret_cast<LPARAM>(&e))==12345;
 if(passed){systemKeys[vk]=press;if(vk==VK_LCONTROL)systemKeys[VK_CONTROL]=press;if(vk==VK_LSHIFT)systemKeys[VK_SHIFT]=press;if(vk==VK_LMENU)systemKeys[VK_MENU]=press;}
 return passed;
}
void run(){
 for(unsigned win:{unsigned(VK_LWIN),unsigned(VK_RWIN)})for(unsigned key:{unsigned('D'),unsigned('K'),unsigned(VK_TAB),unsigned(VK_ESCAPE),unsigned(VK_RETURN)}){
  chords=0;int before=removes;
  check(PaneRecordKeysBegin(record)==0&&PaneRecordKeysActive(),"hook on while recording");
  check(!feed(win,true)&&!feed(win,true),"Win never reaches the system");
  check(!feed(key,true)&&chords==1&&lastModifiers==8&&lastKey==key,"Win combo is recorded");
  PaneRecordKeysEnd();
  check(PaneRecordKeysActive()!=0,"stays until the swallowed keys are released");
  check(!feed(key,true)&&chords==1,"repeat after recording is swallowed");
  check(!feed('X',true)&&!feed('X',false)&&chords==1,"keys pressed while Win is still down are not typed");
  check(!feed(key,false)&&PaneRecordKeysActive(),"key release swallowed");
  check(!feed(win,false)&&!PaneRecordKeysActive()&&removes==before+1,"unhooks after the last release");
  check(!systemKeys[win]&&!systemKeys[key],"system never sees a stuck key");
 }
 // 其他修饰键照常交给系统，组合里带上
 chords=0;PaneRecordKeysBegin(record);
 check(feed(VK_LSHIFT,true)&&!feed(VK_LWIN,true)&&!feed('S',true)&&lastModifiers==12&&lastKey=='S',"Win+Shift+S");
 check(!feed('S',false)&&!feed(VK_LWIN,false)&&feed(VK_LSHIFT,false),"Shift passes through");
 check(!feed(VK_LWIN,true)&&feed(VK_LCONTROL,true)&&feed(VK_LMENU,true)&&!feed(VK_F5,true)&&lastModifiers==11,"Ctrl+Alt+Win+F5");
 feed(VK_F5,false);feed(VK_LMENU,false);feed(VK_LCONTROL,false);feed(VK_LWIN,false);
 // 没按 Win：全部放行
 chords=0;
 check(feed('D',true)&&feed('D',false)&&feed(VK_ESCAPE,true)&&feed(VK_ESCAPE,false)&&feed(VK_LCONTROL,true)&&feed('C',true)&&feed('C',false)&&feed(VK_LCONTROL,false)&&chords==0,"keys without Win pass through");
 // 单按 Win 不弹开始菜单，也不算录到
 check(!feed(VK_LWIN,true)&&!feed(VK_LWIN,false)&&chords==0,"lone Win is quiet");
 check(feed(VK_LWIN,true,pane::InputTag)&&feed(VK_LWIN,false,pane::InputTag)&&chords==0,"own input passes through");
 PaneRecordKeysEnd();check(!PaneRecordKeysActive(),"nothing pending: unhooks at once");
 // 开始录入前 Win 已经按着：松开必须还给系统
 systemKeys[VK_LWIN]=true;PaneRecordKeysBegin(record);chords=0;
 check(feed(VK_LWIN,true)&&!feed('E',true)&&chords==1&&!feed('E',false)&&feed(VK_LWIN,false)&&!systemKeys[VK_LWIN],"Win held before recording is released to the system");
 PaneRecordKeysEnd();
 // 还没松开就又开始录
 PaneRecordKeysBegin(record);feed(VK_LWIN,true);feed('D',true);PaneRecordKeysEnd();chords=0;int before=installs;
 PaneRecordKeysBegin(record);
 check(installs==before&&!feed('D',false)&&!feed('G',true)&&chords==1&&lastKey=='G',"restart while Win is still held");
 feed('G',false);feed(VK_LWIN,false);PaneRecordKeysEnd();check(!PaneRecordKeysActive(),"restart cleans up");
 // 松开被锁屏收走：定时卸钩
 PaneRecordKeysBegin(record);feed(VK_LWIN,true);feed('L',true);PaneRecordKeysEnd();
 check(PaneRecordKeysActive()!=0,"waits for the release");recordkeys::expired(nullptr,0,0,0);
 check(!PaneRecordKeysActive(),"gives up after the timeout");
 allow=false;check(PaneRecordKeysBegin(record)==ERROR_ACCESS_DENIED&&!PaneRecordKeysActive(),"failed hook is reported");PaneRecordKeysEnd();allow=true;
}
int main(){
 pane::diagnostics::Initialize();
 try{run();std::cout<<"PASS record keys assertions="<<checks<<std::endl;return 0;}
 catch(const std::exception& e){std::cerr<<"FAIL assertions="<<checks<<"; "<<e.what()<<std::endl;return 1;}
}
