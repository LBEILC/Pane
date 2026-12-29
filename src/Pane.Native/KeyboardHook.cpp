#define NOMINMAX
#include <windows.h>
#include <atomic>
#include <thread>
#include "Capture.h"
#include "DoubleTap.h"
#include "PolicyEvents.h"
#include "PressPolicy.h"
#include "StartButton.h"
#include "StartKey.h"
#define API extern "C" __declspec(dllexport)
API int PaneWindowFullscreen(HWND window,HMONITOR monitor,const wchar_t* name){
 PolicyGeometry g{};g.window=window;
 readWindowBounds(g,monitor);
 return pressFullscreen(g,name);
}
namespace {
std::thread worker;
std::atomic<DWORD> threadId=0;
std::atomic<bool> active=false;
DWORD startError=0;
HWND target=nullptr;UINT message=0;WPARAM generation=0;
unsigned launcher=0,clipboard=0,words=0,memo=0,library=0,memoOpen=0;
bool pauseInFullscreen=true;
pane::DoubleTap recognizer;
// 代替开始菜单（2026-11-28）：1 = 单按 Win，2 = 点任务栏开始按钮，都按启动器热键处理（开着时收起）。
int startFlags=0;
pane::WinTap winTap;
// 屏蔽键在 Win 刚按下后就发（issue 152）：原来等到松开时才在回调里发，回调一旦超过系统的钩子时限，系统照样打开开始菜单，随后 Pane 也打开。
constexpr UINT MaskMessage=WM_APP+1;
constexpr LPARAM MaskAttempts=5;
unsigned maskedWin=0;   // 这次按住期间已经屏蔽过的 Win；松开时不用再替换
bool masking=false;
bool swallowUp=false;
bool keyPressed(unsigned vk){return (GetAsyncKeyState(static_cast<int>(vk))&0x8000)!=0;}
INPUT keyInput(WORD vk,bool up){
 INPUT i{};i.type=INPUT_KEYBOARD;i.ki.wVk=vk;i.ki.dwExtraInfo=pane::InputTag;
 i.ki.dwFlags=(up?KEYEVENTF_KEYUP:0)|(vk==VK_LWIN||vk==VK_RWIN?KEYEVENTF_EXTENDEDKEY:0);
 return i;
}
// 用未分配的虚拟键组成组合键，阻止系统将此次释放解释为打开开始菜单。
bool releaseQuietly(unsigned win){
 INPUT inputs[]{keyInput(0xE8,false),keyInput(0xE8,true),keyInput(static_cast<WORD>(win),true)};
 UINT count=SendInput(3,inputs,sizeof(INPUT));
 if(count==1)SendInput(1,&inputs[1],sizeof(INPUT));
 // 注入失败时保留物理 Win 松开事件，避免系统继续认为 Win 被按着。
 return count==3;
}
// 在钩子线程的消息循环里调用。系统还没记下 Win 按下时先不发，否则屏蔽键排在 Win 前面、不起作用。
void maskStartMenu(unsigned win,LPARAM attempt){
 if(!winTap.clean||maskedWin||winTap.held!=(win==VK_LWIN?1u:2u))return;
 if(!keyPressed(win)){
  if(attempt<MaskAttempts){Sleep(1);PostThreadMessageW(GetCurrentThreadId(),MaskMessage,win,attempt+1);}
  return;
 }
 INPUT inputs[]{keyInput(0xE8,false),keyInput(0xE8,true)};
 masking=true;   // 注入时回调在本线程重入，不能算成「按住期间按了别的键」
 UINT count=SendInput(2,inputs,sizeof(INPUT));
 if(count==1)SendInput(1,&inputs[1],sizeof(INPUT));
 masking=false;
 if(count==2)maskedWin=win;
}
bool foregroundFull(){
 HWND window=GetForegroundWindow();
 wchar_t name[256]{};GetClassNameW(window,name,256);
 return PaneWindowFullscreen(window,MonitorFromWindow(window,MONITOR_DEFAULTTONEAREST),name)!=0;
}
LRESULT CALLBACK keyboard(int code,WPARAM kind,LPARAM data){
 if(code>=0&&!masking){
  auto& event=*reinterpret_cast<KBDLLHOOKSTRUCT*>(data);
  bool down=kind==WM_KEYDOWN||kind==WM_SYSKEYDOWN;
  bool up=kind==WM_KEYUP||kind==WM_SYSKEYUP;
  if(down||up){
   bool own=pane::ownInput(event.dwExtraInfo)||pane::simulatingInput.load()!=0;
   uint64_t serial=pane::mouseDownSerial.load()+pane::panelKeySerial.load();
   auto key=recognizer.feed(event.vkCode,down,event.time,own,serial,keyPressed);
   unsigned id=key&&key==launcher?1:key&&key==clipboard?2:key&&key==words?4:key&&key==memo?0xbfff:key&&key==library?0xbffe:key&&key==memoOpen?0xbffd:0;
   if(id&&((id>=4&&id!=0xbffe)||!pauseInFullscreen||!foregroundFull()))PostMessageW(target,message,generation,static_cast<LPARAM>(id));
   if(startFlags&1){
    bool win=pane::WinTap::isWin(event.vkCode),other=win&&keyPressed(event.vkCode==VK_LWIN?VK_RWIN:VK_LWIN);
    bool modified=down&&win&&(keyPressed(VK_CONTROL)||keyPressed(VK_MENU)||keyPressed(VK_SHIFT)||other);
    bool fresh=down&&win&&!own&&winTap.press(event.vkCode,keyPressed(event.vkCode),other,event.time);
    if(fresh)maskedWin=0;
    bool tap=winTap.feed(event.vkCode,down,own,serial,modified);
    if(fresh&&winTap.clean)PostThreadMessageW(GetCurrentThreadId(),MaskMessage,event.vkCode,0);
    if(tap){
     // 已经屏蔽过：真实的松开照常放行，回调里不再注入。没屏蔽上（按得极快、注入被拦）才在这里替换。
     bool masked=maskedWin==event.vkCode;
     if(masked||releaseQuietly(event.vkCode)){
      PostMessageW(target,message,generation,(startFlags&4)?0xbffe:1);
      if(!masked)return 1;
     }
    }
   }
  }
 }
 return CallNextHookEx(nullptr,code,kind,data);
}
LRESULT CALLBACK mouse(int code,WPARAM kind,LPARAM data){
 if(code>=0){
  auto& event=*reinterpret_cast<MSLLHOOKSTRUCT*>(data);
  if(!pane::ownInput(event.dwExtraInfo)){
   // 包括随后会吞掉的开始按钮按下，避免再在 Win 松开时触发一次。
   if(kind==WM_LBUTTONDOWN||kind==WM_RBUTTONDOWN||kind==WM_MBUTTONDOWN||kind==WM_XBUTTONDOWN)pane::mouseDownSerial.fetch_add(1);
   if(kind==WM_LBUTTONDOWN){
    swallowUp=pane::StartButtonHit(event.pt)&&PostMessageW(target,message,generation,(startFlags&4)?0xbffe:1);
    if(swallowUp)return 1;
   }
   if(kind==WM_LBUTTONUP&&swallowUp){swallowUp=false;return 1;}
  }
 }
 return CallNextHookEx(nullptr,code,kind,data);
}
}
// 仅由宿主线程串行调用；等待发生在安装/卸载路径，回调没有等待。
API void PaneKeyboardStop(){
 if(worker.joinable()){PostThreadMessageW(threadId.load(),WM_QUIT,0,0);worker.join();}
 threadId=0;
 pane::StartButtonsWatch(false);
}
API int PaneKeyboardStartWithMemoOpen(HWND window,UINT msg,WPARAM epoch,unsigned first,unsigned second,unsigned third,unsigned fourth,int pauseWhenFull,int start,unsigned fifth,unsigned open){
 PaneKeyboardStop();
 if(!first&&!second&&!third&&!fourth&&!fifth&&!open&&!start)return 0;
 HANDLE ready=CreateEventW(nullptr,TRUE,FALSE,nullptr);
 if(!ready)return static_cast<int>(GetLastError());
 target=window;message=msg;generation=epoch;launcher=first;clipboard=second;words=third;memo=fourth;library=fifth;memoOpen=open;recognizer={};startError=0;
 pauseInFullscreen=pauseWhenFull!=0;startFlags=start;winTap={};maskedWin=0;swallowUp=false;
 bool watchButtons=false;
 try {worker=std::thread([ready,&watchButtons]{
  SetThreadDescription(GetCurrentThread(),L"Pane 双击修饰键");
  SetThreadPriority(GetCurrentThread(),THREAD_PRIORITY_HIGHEST);   // 系统忙时也要在时限内答复钩子
  MSG event{};PeekMessageW(&event,nullptr,0,0,PM_NOREMOVE);threadId=GetCurrentThreadId();
  HMODULE module=nullptr;
  GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,reinterpret_cast<LPCWSTR>(&keyboard),&module);
  auto hook=SetWindowsHookExW(WH_KEYBOARD_LL,keyboard,module,0);
  if(!hook)startError=GetLastError();
  // 开始按钮的鼠标钩子挂不上时只少这一项，单按 Win 和连按两下照常。
  HHOOK click=hook&&(startFlags&2)?SetWindowsHookExW(WH_MOUSE_LL,mouse,module,0):nullptr;
  watchButtons=click!=nullptr;
  active=hook!=nullptr;SetEvent(ready);
  if(hook){while(GetMessageW(&event,nullptr,0,0)>0){if(!event.hwnd&&event.message==MaskMessage){maskStartMenu(static_cast<unsigned>(event.wParam),event.lParam);continue;}TranslateMessage(&event);DispatchMessageW(&event);}UnhookWindowsHookEx(hook);}
  if(click)UnhookWindowsHookEx(click);
  active=false;
 });}catch(...){CloseHandle(ready);return ERROR_NOT_ENOUGH_MEMORY;}
 WaitForSingleObject(ready,INFINITE);CloseHandle(ready);
 if(startError)PaneKeyboardStop();
 else if(watchButtons)pane::StartButtonsWatch(true);
 return static_cast<int>(startError);
}
API int PaneKeyboardStartWithLibrary(HWND window,UINT msg,WPARAM epoch,unsigned first,unsigned second,unsigned third,unsigned fourth,int pauseWhenFull,int start,unsigned fifth){
 return PaneKeyboardStartWithMemoOpen(window,msg,epoch,first,second,third,fourth,pauseWhenFull,start,fifth,0);
}
API int PaneKeyboardStart(HWND window,UINT msg,WPARAM epoch,unsigned first,unsigned second,unsigned third=0,unsigned fourth=0,int pauseWhenFull=1,int start=0){
 return PaneKeyboardStartWithLibrary(window,msg,epoch,first,second,third,fourth,pauseWhenFull,start,0);
}
API int PaneKeyboardActive(){return active?1:0;}
