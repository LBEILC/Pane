#define NOMINMAX
#include <windows.h>
#include <iostream>
#include <filesystem>
#include <fstream>
#include <sstream>
#ifdef PANE_BEFORE
#include "../../.codex-runs/032/before/PolicyEvents.h"
#else
#include "../../src/Pane.Native/PolicyEvents.h"
#endif
#include "../../src/Pane.Native/PressPolicy.h"
PolicyGeometry fixture{reinterpret_cast<HWND>(123),reinterpret_cast<HWND>(123),456,{0,0,600,400},{0,0,1920,1080},96,true};
PressIdentity fixtureIdentity{L"C:\\fixture.exe",L"Fixture",false,true};
PolicyGeometry testGeometry(POINT){return fixture;}
PressIdentity testIdentity(const PolicyGeometry&,bool){return fixtureIdentity;}
LRESULT nextHook(HHOOK,int,WPARAM,LPARAM){return 0;}
// 驱动真实钩子入口，系统输入状态和临时修饰键观察均隔离于用户桌面。
int fakeDown=0,watchCount=0;
SHORT fixtureKeyState(int vk){return vk==fakeDown?static_cast<SHORT>(0x8000):0;}
HHOOK fixtureInstall(int kind,HOOKPROC,HMODULE,DWORD){if(kind==WH_KEYBOARD_LL)watchCount++;return reinterpret_cast<HHOOK>(1);}
BOOL fixtureUnhook(HHOOK){watchCount--;return TRUE;}
#define GetAsyncKeyState fixtureKeyState
#define SetWindowsHookExW fixtureInstall
#define UnhookWindowsHookEx fixtureUnhook
#define policyGeometry testGeometry
#define PANE_TEST_IDENTITY
#define cachedIdentity testIdentity
#define CallNextHookEx nextHook
#ifdef PANE_BEFORE
#include "../../.codex-runs/032/before/Hook.cpp"
#else
#include "../../src/Pane.Native/Hook.cpp"
#endif
#undef policyGeometry
#undef cachedIdentity
#undef CallNextHookEx
int checks=0,failures=0;
void check(bool value,const char* name){checks++;if(!value){failures++;std::cout<<"FAIL "<<name<<'\n';}}
#ifndef PANE_BEFORE
void programRuleCases(){
 std::ifstream cases(std::filesystem::path(__FILE__).parent_path().parent_path()/"ProgramRuleCases.txt");
 check(cases.is_open(),"shared program rule cases");
 wchar_t windows[MAX_PATH+1]{};
 GetWindowsDirectoryW(windows,MAX_PATH+1);
 for(std::string line;std::getline(cases,line);){
  if(line.empty()||line.front()=='#')continue;
  std::istringstream row(line);
  std::vector<std::wstring> fields;
  for(std::string part;std::getline(row,part,'|');){
   std::wstring value(part.begin(),part.end());
   if(value.compare(0,5,L"%WIN%")==0)value.replace(0,5,windows);
   fields.push_back(std::move(value));
  }
  int ruleCount=fields.at(3).empty()?1:2,winner=std::stoi(fields.at(4));
  for(int disabled=0;disabled<=ruleCount;++disabled){
   PanePressPolicyBegin(1,0,0,0,4,400,0);
   for(int i=1;i<=ruleCount;++i){
    auto& spec=fields[i+1];
    auto split=spec.find(L'@');
    auto path=spec.substr(0,split);
    PanePressPolicyRule(path.c_str(),split==std::wstring::npos?nullptr:spec.c_str()+split+1,i==disabled,0);
    PanePressPolicyRule(path.c_str(),nullptr,1,1);
   }
   PanePressPolicyCommit();
   auto result=decidePress(*pressPolicy.read(),fixture,{fields[1],L"Fixture"});
   std::string name=line.substr(0,line.find('|'));
   check(result.enabled==(winner==0||winner!=disabled),(name+" gesture").c_str());
   check(result.superButton==(fields[5]==L"1"?0:4),(name+" super").c_str());
  }
 }
}
#endif
void reset(){capture={};updateTimer();head=tail=0;}
void publish(){auto revision=PanePolicyBegin();PanePolicy(reinterpret_cast<intptr_t>(fixture.window),fixture.pid,0,0,96,0,1,0);PanePolicyCommit(revision);}
LRESULT raw(WPARAM message,int x=0,DWORD flags=0,ULONG_PTR tag=0){MSLLHOOKSTRUCT p{};p.pt={x,0};p.flags=flags;p.dwExtraInfo=tag;return hook(HC_ACTION,message,reinterpret_cast<LPARAM>(&p));}
void configure(int paused=0){
#ifndef PANE_BEFORE
 PanePressPolicyBegin(1,0,1,paused,4,400,1);PanePressPolicyCommit();
#else
 (void)paused;
#endif
}
void gesture(const char* scenario,int delay,DWORD flags){
 check(raw(WM_RBUTTONDOWN,40,flags)==1,scenario);
 if(delay)Sleep(delay);
 raw(WM_MOUSEMOVE,140,flags);raw(WM_RBUTTONUP,140,flags);
 Event e{};int begin=0,point=0,end=0,replay=0;
 while(PanePoll(&e)){begin+=e.kind==pane::Begin;point+=e.kind==pane::Point;end+=e.kind==pane::End;replay+=e.kind==pane::Replay;}
 check(begin==1&&point==1&&end==1&&replay==0,"fast gesture emits ordered session without click replay");reset();
}
#ifndef PANE_BEFORE
LRESULT sideButton(WPARAM message,int side,DWORD flags=0){
 MSLLHOOKSTRUCT input{};input.mouseData=static_cast<DWORD>(side<<16);input.flags=flags;
 return hook(HC_ACTION,message,reinterpret_cast<LPARAM>(&input));
}
void taskbarAndTrayCases(){
 PressPolicy policy;
 policy.mouseMask=2|8;
 auto identity=fixtureIdentity;
 for(auto name:{L"Shell_TrayWnd",L"Shell_SecondaryTrayWnd",L"NotifyIconOverflowWindow",L"TopLevelWindowForOverflowXamlIsland"}){
  identity.windowClass=name;
  auto decision=decidePress(policy,fixture,identity);
  check(decision.enabled==0&&decision.superButton==0&&decision.mouseMask==policy.mouseMask,"taskbar or tray passes gestures and retains mouse bindings");
 }
 for(auto name:{L"Progman",L"WorkerW",L"CabinetWClass"}){
  identity.windowClass=name;
  auto decision=decidePress(policy,fixture,identity);
  check(decision.enabled==policy.enabled&&decision.superButton==policy.superButton&&decision.mouseMask==policy.mouseMask,"desktop or Explorer retains press policy");
 }
 configure();
 fixtureIdentity.windowClass=L"TopLevelWindowForOverflowXamlIsland";
 for(int click=0;click<2;++click){
  check(raw(WM_RBUTTONDOWN)==0,"tray right down passes");
  check(raw(WM_RBUTTONUP)==0,"tray right up passes");
 }
 Event e{};
 check(!PanePoll(&e)&&!capture.active,"consecutive tray clicks produce no gesture or replay");
 fixtureIdentity.windowClass=L"Fixture";
}
void mouseCases(){
 auto policy=[](int mask,int generation){PaneMouseFence(generation,0);PanePressPolicyBegin(0,0,0,1,0,400,0);
  PanePressMouse(mask,generation);PanePressPolicyCommit();};
 auto down=[](){return raw(WM_MBUTTONDOWN);};
 auto up=[](int x=0){return raw(WM_MBUTTONUP,x);};
 Event e{};
 auto hit=[&](){return PanePoll(&e)!=0&&e.kind==9&&e.value==2&&PaneMouseCurrent(e.x,e.y);};
 reset();policy(2,10);
 check(down()==1&&PaneMouseOwned()&&watchCount==1,"mouse alone owns down while gestures paused");
 check(up()==1&&hit()&&!PanePoll(&e)&&!PaneMouseOwned()&&!watchCount,"one action on paired release, observer released");
 for(int reason=0;reason<9;reason++){
  policy(2,20+reason);check(down()==1,"cancellable physical press");
  switch(reason){
  case 0: shortPress.started-=GetDoubleClickTime()+1;break;
  case 1: raw(WM_MOUSEMOVE,32);raw(WM_MOUSEMOVE);break;
  case 2: break; // 在最终松开的位置检查移动
  case 3: fixture.pid++;raw(WM_MOUSEMOVE);fixture.pid--;break;
  case 4: raw(WM_MOUSEWHEEL);break;
  case 5: check(raw(WM_LBUTTONDOWN)==0,"other button passes");break;
  case 6: {KBDLLHOOKSTRUCT k{};k.vkCode=VK_LCONTROL;modifierEvent(HC_ACTION,WM_KEYDOWN,reinterpret_cast<LPARAM>(&k));break;}
  case 7: policy(0,99);break;
  case 8: PanePressPolicyBegin(0,0,0,0,0,400,0);PanePressMouse(2,28);PanePressPolicyCommit();break;
  }
  check(up(reason==2?32:0)==1&&!PanePoll(&e)&&!watchCount,"cancel consumes only release, never replay");
  if(reason==5)check(raw(WM_LBUTTONUP)==0,"other release passes");
 }
 policy(2,40);check(down()==1&&up()==1&&hit(),"valid before queued generation expires");
 policy(2,41);check(!PaneMouseCurrent(e.x,e.y),"discard delayed action");
 for(int key:{VK_SHIFT,VK_LBUTTON}){fakeDown=key;check(down()==0&&up()==0,"mixed down and up pass");fakeDown=0;}
 fixture.rect=fixture.monitor;check(down()==0&&up()==0,"fullscreen pair passes");fixture.rect={0,0,600,400};
 fixtureIdentity.integrityKnown=false;check(down()==0&&up()==0,"unknown integrity pair passes");fixtureIdentity.integrityKnown=true;
 fixtureIdentity.higherIntegrity=true;check(down()==0&&up()==0,"elevated pair passes");fixtureIdentity.higherIntegrity=false;
 for(int super:{0,1}){
  PanePressPolicyBegin(0,0,0,0,0,400,0);PanePressMouse(2,41);
  PanePressPolicyRule(fixtureIdentity.path.c_str(),super?nullptr:L"Fixture",1,super);PanePressPolicyCommit();
  check(down()==0&&up()==0,"gesture or panel exclusion passes");
 }
 policy(2,42);PaneMouseFence(42,reinterpret_cast<intptr_t>(fixture.window));check(down()==0&&up()==0,"recording window passes");
 policy(2,43);
 check(raw(WM_MBUTTONDOWN,0,LLMHF_INJECTED,pane::InputTag)==0&&
       raw(WM_MBUTTONUP,0,LLMHF_INJECTED,pane::InputTag)==0&&!PanePoll(&e),"own injected pair passes");
 for(DWORD downFlags:{DWORD(0),DWORD(LLMHF_INJECTED)})for(DWORD upFlags:{DWORD(0),DWORD(LLMHF_INJECTED)}){
  check(raw(WM_MBUTTONDOWN,0,downFlags)==1,"physical or injected middle down captured");
  check(raw(WM_MBUTTONUP,0,upFlags)==1&&hit()&&!PanePoll(&e)&&!PaneMouseOwned(),"paired middle up dispatches once across input sources");
 }
 for(WPARAM message:{WM_MOUSEMOVE,WM_LBUTTONDOWN,WM_MOUSEWHEEL}){
  check(raw(WM_MBUTTONDOWN,0,LLMHF_INJECTED)==1,"cancellable injected press");
  shortPress.dpi=96;
  check(raw(message,message==WM_MOUSEMOVE?8:0,LLMHF_INJECTED)==0,"injected movement, other button or wheel passes");
  if(message==WM_LBUTTONDOWN)check(raw(WM_LBUTTONUP,0,LLMHF_INJECTED)==0,"injected mixed release passes");
  check(raw(WM_MBUTTONUP,0,LLMHF_INJECTED)==1&&!PanePoll(&e)&&!watchCount,"cancelled injected press releases without action");
 }
 for(int side:{1,2})for(DWORD flags:{DWORD(0),DWORD(LLMHF_INJECTED)}){
  int mask=side==1?4:8;
  policy(mask,43+side);
  check(sideButton(WM_XBUTTONDOWN,side,flags)==1,"side down captured");
  check(sideButton(WM_XBUTTONUP,side,flags)==1&&PanePoll(&e)&&e.kind==9&&e.value==mask&&!PanePoll(&e),"side action once, correct mask");
 }
 policy(2,46);check(down()==1,"DPI press starts");shortPress.dpi=192;
 raw(WM_MOUSEMOVE,15);check(up(15)==1&&hit(),"less than eight DIP accepted");
 check(down()==1,"second DPI press starts");shortPress.dpi=192;
 check(up(16)==1&&!PanePoll(&e),"exact eight DIP on up cancels");
 policy(2,47);PanePressPolicyBegin(1,0,0,0,0,400,0);PanePressMouse(2,47);PanePressPolicyCommit();
 check(raw(WM_RBUTTONDOWN)==1&&down()==1&&up()==1&&raw(WM_RBUTTONUP)==1,"active gesture retains modifier pair");
 bool modifier=false,action=false;while(PanePoll(&e)){modifier|=e.kind==pane::Modifier;action|=e.kind==9;}
 check(modifier&&!action,"gesture modifier never dispatches global action");
 policy(0,48);check(down()==0&&up()==0&&!PaneMouseOwned()&&!watchCount,"final consumer removed");
 reset();configure();
}
void overlayMiddleCases(){
 const auto previousPid=fixture.pid;
 const auto previousClass=fixtureIdentity.windowClass;
 fixture.pid=GetCurrentProcessId();
 fixtureIdentity.windowClass=L"PaneScreenshotOverlayFixture";
 auto policy=[](bool on,int mouse,int gestures,int panel){
  PaneMouseFence(50,0);
  PanePressPolicyBegin(gestures,0,0,0,panel,400,0);
  PanePressMouse(mouse,50);
  PanePressOverlayMiddle(on);
  PanePressPolicyCommit();
 };
 Event e{};
 auto expectAction=[&](int button){return PanePoll(&e)&&e.kind==9&&e.value==button&&!PanePoll(&e);};
 for(int owner=0;owner<3;++owner){
  const int mouse=owner==0?2:0,gestures=owner==1?2:0,panel=owner==2?2:0;
  policy(true,mouse,gestures,panel);
  for(DWORD flags:{DWORD(0),DWORD(LLMHF_INJECTED)}){
   check(raw(WM_MBUTTONDOWN,0,flags)==0&&passingButtons==2&&!capture.active&&!PaneMouseOwned(),"overlay owns new middle press");
   check(raw(WM_MBUTTONUP,0,flags)==0&&!passingButtons&&!PanePoll(&e),"overlay release passes without events");
  }
  policy(false,mouse,gestures,panel);
  check(raw(WM_MBUTTONDOWN)==1,"disabled overlay option restores configured owner");
  if(panel)capture.started-=400;
  check(raw(WM_MBUTTONUP)==1,"configured owner consumes release");
  if(mouse)check(expectAction(2),"restored middle hotkey");
  else check(PanePoll(&e)&&e.kind==pane::Begin&&PanePoll(&e)&&e.kind==(panel?pane::Super:pane::Replay)&&!PanePoll(&e),"restored gesture or panel");
 }
 policy(true,2|4,1,0);
 check(sideButton(WM_XBUTTONDOWN,1)==1&&sideButton(WM_XBUTTONUP,1)==1&&expectAction(4),"overlay retains side hotkey");
 check(raw(WM_RBUTTONDOWN)==1&&raw(WM_MBUTTONDOWN)==1&&raw(WM_MBUTTONUP)==1&&raw(WM_RBUTTONUP)==1,"active overlay gesture keeps middle modifier");
 check(PanePoll(&e)&&e.kind==pane::Begin&&PanePoll(&e)&&e.kind==pane::Modifier&&e.value==4&&
       PanePoll(&e)&&e.kind==pane::End&&!PanePoll(&e),"overlay gesture emits middle modifier only within gesture");
 fixture.pid=GetCurrentProcessId()+1;
 check(raw(WM_MBUTTONDOWN)==1&&raw(WM_MBUTTONUP)==1&&expectAction(2),"foreign overlay class retains middle hotkey");
 fixture.pid=GetCurrentProcessId();fixtureIdentity.windowClass=L"Fixture";
 check(raw(WM_MBUTTONDOWN)==1&&raw(WM_MBUTTONUP)==1&&expectAction(2),"other local window retains middle hotkey");
 fixture.pid=previousPid;fixtureIdentity.windowClass=previousClass;
 reset();configure();
}
#endif
#include "../../src/Pane.Native/ProcessErrorMode.h"
int main(){
    pane::diagnostics::Initialize();
running=true;observe=false;configure();
 for(DWORD flags:{DWORD(0),DWORD(LLMHF_INJECTED)}){
  publish();fixture.window=reinterpret_cast<HWND>(reinterpret_cast<intptr_t>(fixture.window)+1);fixture.pid++;
  gesture("new window before asynchronous notification",0,flags);
  for(int delay:{0,1,10,30}){publish();raw(WM_MOUSEMOVE,40,flags);gesture("move invalidates policy immediately before press",delay,flags);}
  publish();windowEvent(nullptr,EVENT_OBJECT_SHOW,fixture.window,OBJID_WINDOW,0,0,0);gesture("window notification before background refresh",0,flags);
  publish();PanePolicyBegin();gesture("press while background refresh is in progress",0,flags);
 }
#ifndef PANE_BEFORE
 taskbarAndTrayCases();mouseCases();overlayMiddleCases();programRuleCases();
 configure();publish();fixtureIdentity.path.clear();check(raw(WM_RBUTTONDOWN)==1,"unknown process path still captures");reset();
 fixtureIdentity.path=L"C:\\fixture.exe";
 PanePressPolicyBegin(1,0,1,0,4,400,1);PanePressPolicyRule(L"c:\\FIXTURE.exe",nullptr,1,0);PanePressPolicyCommit();
 check(raw(WM_RBUTTONDOWN)==0&&!capture.active,"confirmed disabled process passes through");
 PanePressPolicyBegin(1,0,1,0,4,400,1);PanePressPolicyRule(fixtureIdentity.path.c_str(),nullptr,1,0);PanePressPolicyRule(fixtureIdentity.path.c_str(),L"Fixture",0,0);PanePressPolicyCommit();
 check(raw(WM_RBUTTONDOWN)==1,"specific class overrides disabled path");reset();
 fixtureIdentity.windowClass=L"fixture";check(raw(WM_RBUTTONDOWN)==0,"class matching remains case sensitive");fixtureIdentity.windowClass=L"Fixture";
 configure(1);check(raw(WM_RBUTTONDOWN)==0,"pause respected");configure();
 fixture.rect=fixture.monitor;check(raw(WM_RBUTTONDOWN)==0,"fullscreen pause respected");
 fixtureIdentity.windowClass=L"WorkerW";check(raw(WM_RBUTTONDOWN)==1,"desktop is not fullscreen app");reset();
 fixture.rect={0,0,600,400};fixtureIdentity.windowClass=L"Fixture";
 check(raw(WM_RBUTTONDOWN,0,LLMHF_INJECTED,pane::InputTag)==0,"own replay never recaptured");
 check(raw(WM_RBUTTONDOWN,0,LLMHF_INJECTED)==1,"foreign injected right click captured");raw(WM_RBUTTONUP,0,LLMHF_INJECTED);
 Event e{};PanePoll(&e);check(PanePoll(&e)&&e.kind==pane::Replay,"ordinary foreign injected click replayed");reset();
 check(captureTimer==0,"no idle capture timer");
 fixtureIdentity.higherIntegrity=true;
 check(raw(WM_RBUTTONDOWN)==0&&!capture.active,"higher integrity right passes");
 check(raw(WM_MBUTTONDOWN)==0&&!capture.active,"higher integrity middle passes");
 MSLLHOOKSTRUCT side{};side.mouseData=XBUTTON1<<16;
 check(hook(HC_ACTION,WM_XBUTTONDOWN,reinterpret_cast<LPARAM>(&side))==0&&!capture.active,"higher integrity super passes");
 fixtureIdentity.higherIntegrity=false;
 check(!HookHealth::slow(0,1000),"zero duration healthy");
 check(!HookHealth::slow(1000,1000),"threshold not exceeded");
 check(HookHealth::slow(1001,1000),"slow callback requests repair");
 check(!HookHealth::slow(1001,0),"invalid clock ignored");
 check(HookHealth::slow(2000,1000),"long callback requests repair");
 // 055：仅超级面板的策略不拦右键，也不产生手势会话；侧键仍保留短按补发和长按。
 reset();PanePressPolicyBegin(0,0,1,0,4,400,1);PanePressPolicyCommit();
 for(DWORD flags:{DWORD(0),DWORD(LLMHF_INJECTED)}){
  check(raw(WM_RBUTTONDOWN,0,flags)==0,"super only right down passes");
  check(raw(WM_MOUSEMOVE,100,flags)==0,"super only move passes");
  check(raw(WM_RBUTTONUP,100,flags)==0,"super only right up passes");
  Event sample{};check(PanePoll(&sample)==0&&!capture.active,"super only no gesture events");
 }
 side={};side.mouseData=XBUTTON1<<16;
 check(hook(HC_ACTION,WM_XBUTTONDOWN,reinterpret_cast<LPARAM>(&side))==1,"super only side down captured");
 check(hook(HC_ACTION,WM_XBUTTONUP,reinterpret_cast<LPARAM>(&side))==1,"super only side up captured");
 Event sample{};PanePoll(&sample);check(PanePoll(&sample)&&sample.kind==pane::Replay,"super only short press replay retained");reset();
 check(hook(HC_ACTION,WM_XBUTTONDOWN,reinterpret_cast<LPARAM>(&side))==1,"super only hold starts");
 capture.started=GetTickCount64()-400;MSG tick{};tick.message=WM_TIMER;tick.wParam=captureTimer;dispatch(tick);
 bool superRequest=false;while(PanePoll(&sample))superRequest|=sample.kind==pane::Super;
 check(superRequest,"super only hold requests panel");reset();
 PanePressPolicyBegin(0,0,1,0,0,400,1);PanePressPolicyCommit();
 check(hook(HC_ACTION,WM_XBUTTONDOWN,reinterpret_cast<LPARAM>(&side))==0,"both off side key passes");
 auto process=queryProcessIdentity(GetCurrentProcessId());IdentitySnapshot cache;cache.processes.push_back(process);
 check(findIdentity(cache,GetCurrentProcessId())==process.get()&&process->known,"real identity cached and integrity known");
 check(findIdentity(cache,0)==nullptr,"cache miss");
 check(process->created.dwLowDateTime||process->created.dwHighDateTime,"creation identity recorded");
#endif
 running=false;std::cout<<"assertions="<<checks<<" failures="<<failures<<"; realInput=0; globalHook=0\n";return failures?1:0;
}
