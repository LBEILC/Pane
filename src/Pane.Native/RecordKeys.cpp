#define NOMINMAX
#include <windows.h>
#include "Capture.h"
#include "RecordKeys.h"
#define API extern "C" __declspec(dllexport)
// 只在设置里录入快捷键的那几秒挂钩，装在调用它的界面线程上；回调里只把组合键交出去，不做别的事。
namespace recordkeys {
using Callback=void(__stdcall*)(unsigned modifiers,unsigned key);
HHOOK hook=nullptr;
Callback callback=nullptr;
UINT_PTR timer=0;
pane::RecordKeys state;
bool held(int key){return (GetAsyncKeyState(key)&0x8000)!=0;}
void remove(){
 if(timer){KillTimer(nullptr,timer);timer=0;}
 if(hook){UnhookWindowsHookEx(hook);hook=nullptr;}
 callback=nullptr;state={};
}
void CALLBACK expired(HWND,UINT,UINT_PTR,DWORD){remove();}
LRESULT CALLBACK keyboard(int code,WPARAM kind,LPARAM data){
 if(code<0)return CallNextHookEx(nullptr,code,kind,data);
 const auto& key=*reinterpret_cast<KBDLLHOOKSTRUCT*>(data);
 if(pane::ownInput(key.dwExtraInfo)||pane::simulatingInput.load()!=0)return CallNextHookEx(nullptr,code,kind,data);
 bool down=kind==WM_KEYDOWN||kind==WM_SYSKEYDOWN;
 auto result=state.feed(key.vkCode,down,held(static_cast<int>(key.vkCode)));
 if(result.chord&&callback)
  callback((held(VK_CONTROL)?1u:0u)|(held(VK_MENU)?2u:0u)|(held(VK_SHIFT)?4u:0u)|8u,result.chord);
 if(state.ending&&!state.pending())remove();
 return result.swallow?1:CallNextHookEx(nullptr,code,kind,data);
}
}
// 修饰键的位与 Pane.Settings.KeyModifiers 一致。挂不上钩子时返回错误码，录入框照旧只能录系统没占用的组合键。
API int PaneRecordKeysBegin(recordkeys::Callback chord){
 using namespace recordkeys;
 if(timer){KillTimer(nullptr,timer);timer=0;}
 if(!hook){
  HMODULE module=nullptr;
  GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,reinterpret_cast<LPCWSTR>(&keyboard),&module);
  hook=SetWindowsHookExW(WH_KEYBOARD_LL,keyboard,module,0);
  if(!hook)return static_cast<int>(GetLastError());
 }
 callback=chord;state.begin(held(VK_LWIN),held(VK_RWIN));
 return 0;
}
API void PaneRecordKeysEnd(){
 using namespace recordkeys;
 if(!hook)return;
 callback=nullptr;state.ending=true;
 // 松开事件可能被锁屏收走，最多等 3 秒。
 if(!state.pending())remove();
 else if(!timer){timer=SetTimer(nullptr,0,3000,expired);if(!timer)remove();}
}
API int PaneRecordKeysActive(){return recordkeys::hook?1:0;}
