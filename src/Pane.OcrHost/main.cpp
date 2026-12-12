#include <windows.h>
#include <bcrypt.h>
#include <werapi.h>
#include "runtime_hash.h"
#include "pipeline.h"

using namespace ocr;
namespace {
constexpr uint32_t magic=0x3152434f;
struct Header { uint32_t magic,id,width,height,length; };
void transfer(void* data,DWORD bytes,bool sending) {
    auto handle=GetStdHandle(sending?STD_OUTPUT_HANDLE:STD_INPUT_HANDLE);
    auto ptr=static_cast<uint8_t*>(data);
    while(bytes) {
        DWORD done=0;
        BOOL ok=sending?WriteFile(handle,ptr,bytes,&done,nullptr):ReadFile(handle,ptr,bytes,&done,nullptr);
        if(!ok || !done) throw std::runtime_error("pipe");
        bytes-=done;ptr+=done;
    }
}
void send(uint32_t value){transfer(&value,sizeof(value),true);}
void verifyRuntime(HANDLE file) {
    auto library=LoadLibraryExW(L"bcrypt.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
    if(!library) throw std::runtime_error("hash");
    auto open=reinterpret_cast<decltype(&BCryptOpenAlgorithmProvider)>(GetProcAddress(library,"BCryptOpenAlgorithmProvider"));
    auto create=reinterpret_cast<decltype(&BCryptCreateHash)>(GetProcAddress(library,"BCryptCreateHash"));
    auto update=reinterpret_cast<decltype(&BCryptHashData)>(GetProcAddress(library,"BCryptHashData"));
    auto finish=reinterpret_cast<decltype(&BCryptFinishHash)>(GetProcAddress(library,"BCryptFinishHash"));
    auto destroy=reinterpret_cast<decltype(&BCryptDestroyHash)>(GetProcAddress(library,"BCryptDestroyHash"));
    auto close=reinterpret_cast<decltype(&BCryptCloseAlgorithmProvider)>(GetProcAddress(library,"BCryptCloseAlgorithmProvider"));
    if(!open || !create || !update || !finish || !destroy || !close) throw std::runtime_error("hash");
    BCRYPT_ALG_HANDLE alg{}; BCRYPT_HASH_HANDLE hash{};
    if(open(&alg,BCRYPT_SHA256_ALGORITHM,nullptr,0)<0 ||
       create(alg,&hash,nullptr,0,nullptr,0,0)<0) throw std::runtime_error("hash");
    std::array<uint8_t,65536> buffer; DWORD n;
    do {
        if(!ReadFile(file,buffer.data(),DWORD(buffer.size()),&n,nullptr) ||
           update(hash,buffer.data(),n,0)<0) throw std::runtime_error("read");
    } while(n);
    std::array<uint8_t,32> value;
    if(finish(hash,value.data(),32,0)<0 || !std::equal(value.begin(),value.end(),runtimeHash))
        throw std::runtime_error("runtime");
    destroy(hash);close(alg,0);FreeLibrary(library);
}
void ORT_API_CALL silent(void*,OrtLoggingLevel,const char*,const char*,const char*,const char*) {}
LONG WINAPI fatal(EXCEPTION_POINTERS*) {TerminateProcess(GetCurrentProcess(),7);return EXCEPTION_EXECUTE_HANDLER;}
}

int wmain(int argc,wchar_t** argv) {
    SetErrorMode(SEM_FAILCRITICALERRORS|SEM_NOGPFAULTERRORBOX|SEM_NOOPENFILEERRORBOX);
    SetUnhandledExceptionFilter(fatal);
    WerSetFlags(WER_FAULT_REPORTING_NO_UI|WER_FAULT_REPORTING_FLAG_NOHEAP|
                WER_FAULT_REPORTING_DISABLE_SNAPSHOT_CRASH|WER_FAULT_REPORTING_FLAG_NO_HEAP_ON_QUEUE);
    try {
        if(argc!=2 || !SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32) ||
           GetFileType(GetStdHandle(STD_INPUT_HANDLE))!=FILE_TYPE_PIPE ||
           GetFileType(GetStdHandle(STD_OUTPUT_HANDLE))!=FILE_TYPE_PIPE) return 2;
        // 父进程先把子进程纳入 Job，再发启动握手。父进程提早退出会在此读到管道关闭。
        uint32_t ready=0;transfer(&ready,sizeof(ready),false);
        if(ready!=magic)return 2;
        wchar_t exe[32768];
        DWORD n=GetModuleFileNameW(nullptr,exe,32768);
        if(!n || n>=32768 || !fs::path(argv[1]).is_absolute()) return 2;
        auto dll=fs::path(exe).parent_path()/L"onnxruntime.dll";
        HANDLE lock=CreateFileW(dll.c_str(),GENERIC_READ,FILE_SHARE_READ,nullptr,OPEN_EXISTING,FILE_FLAG_OPEN_REPARSE_POINT,nullptr);
        if(lock==INVALID_HANDLE_VALUE) return 3;
        verifyRuntime(lock);
        // 固定版本导入表中的系统库先从 System32 映射，避免同名依赖参与目录搜索。
        for(auto name:{L"advapi32.dll",L"dbghelp.dll",L"setupapi.dll",L"dxgi.dll",
                       L"vcruntime140.dll",L"vcruntime140_1.dll",L"msvcp140.dll",L"msvcp140_1.dll"})
            if(!LoadLibraryExW(name,nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32)) return 3;
        HMODULE lib=LoadLibraryExW(dll.c_str(),nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
        auto base=lib?reinterpret_cast<decltype(&OrtGetApiBase)>(GetProcAddress(lib,"OrtGetApiBase")):nullptr;
        if(!base || std::string(base()->GetVersionString())!="1.23.2" || !base()->GetApi(ORT_API_VERSION)) return 3;
        Ort::InitApi(base()->GetApi(ORT_API_VERSION));
        Ort::Env env(ORT_LOGGING_LEVEL_FATAL,"",silent,nullptr);
        env.DisableTelemetryEvents();
        Ort::SessionOptions options;
        options.SetIntraOpNumThreads(2).SetInterOpNumThreads(1).SetExecutionMode(ORT_SEQUENTIAL);
        options.AddConfigEntry("session.intra_op.allow_spinning","0");
        options.AddConfigEntry("session.inter_op.allow_spinning","0");
        Pipeline pipeline(env,argv[1],options);
        for(;;) {
            Header header{}; transfer(&header,sizeof(header),false);
            if(header.magic!=magic || !header.id || !header.width || !header.height ||
                header.width>32768 || header.height>32768 || header.length>128*1024*1024 ||
                uint64_t(header.width)*header.height*4!=header.length) return 4;
            Image image{int(header.width),int(header.height),std::vector<uint8_t>(header.length)};
            transfer(image.pixels.data(),header.length,false);
            auto lines=pipeline.read(image);
            send(magic);send(header.id);send(uint32_t(lines.size()));
            for(auto& line:lines) {
                send(line.left);send(line.top);send(line.right);send(line.bottom);
                transfer(&line.score,sizeof(float),true);
                send(uint32_t(line.text.size()));transfer(line.text.data(),DWORD(line.text.size()),true);
            }
        }
    } catch(...) { return 5; }
}
