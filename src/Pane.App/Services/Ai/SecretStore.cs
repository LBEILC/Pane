using Pane.Localization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Pane.Contracts;

namespace Pane.Services.Ai;

/// <summary>
/// SecretStore 的通用失败（任务 200 7.2）：DPAPI 加解密失败（别的用户、别的电脑、文件损坏）或读写文件失败。
/// AI、翻译、云照旧走 Read / Write（失败时返回 null 或抛 AiCredentialException），只有密钥库用 TryRead / Store 拿到这个类型。
/// </summary>
internal sealed class SecretStoreException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>true = 文件在、但 DPAPI 解不开（或内容不是有效的加密数据）；false = 读写文件本身失败。</summary>
    public bool Undecryptable { get; init; }
}

/// <summary>TryRead 的结果：有值、没有这个文件、文件在但解不开或读不了。</summary>
internal enum SecretReadStatus { Ok, Missing, Unreadable }

// 直接调用当前用户 DPAPI，不新增 NuGet 依赖，不生成明文临时文件。
internal sealed class SecretStore(string directory)
{
    [StructLayout(LayoutKind.Sequential)] struct Blob { public int Size; public nint Data; }
    [DllImport("crypt32.dll",SetLastError=true)] static extern bool CryptProtectData(ref Blob input,nint description,nint entropy,nint reserved,nint prompt,uint flags,out Blob output);
    [DllImport("crypt32.dll",SetLastError=true)] static extern bool CryptUnprotectData(ref Blob input,nint description,nint entropy,nint reserved,nint prompt,uint flags,out Blob output);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint pointer);
    static byte[] Transform(byte[] bytes,bool protect)
    {
        var input=new Blob{Size=bytes.Length,Data=Marshal.AllocHGlobal(bytes.Length)};Blob output=default;
        try {
            Marshal.Copy(bytes,0,input.Data,bytes.Length);
            bool ok=protect?CryptProtectData(ref input,0,0,0,0,1,out output):CryptUnprotectData(ref input,0,0,0,0,1,out output);
            if(!ok)throw new SecretStoreException("DPAPI "+(protect?"protect":"unprotect")+" failed: "+Marshal.GetLastPInvokeError()){Undecryptable=!protect}; // 不翻译：内部异常
            var result=new byte[output.Size];Marshal.Copy(output.Data,result,0,result.Length);return result;
        }finally{for(int i=0;i<input.Size;i++)Marshal.WriteByte(input.Data,i,0);Marshal.FreeHGlobal(input.Data);if(output.Data!=0){for(int i=0;i<output.Size;i++)Marshal.WriteByte(output.Data,i,0);LocalFree(output.Data);}}
    }
    // AI、翻译、云用的读法（行为不变）：没有返回 null；解不开写日志、返回 null；读文件失败抛 AiCredentialException。
    internal string? Read(string name)
    {
        try{
            var path=Path.Combine(directory,name);if(!File.Exists(path))return null;
            byte[] plain=Transform(File.ReadAllBytes(path),false);
            try{return Encoding.UTF8.GetString(plain);}finally{CryptographicOperations.ZeroMemory(plain);}
        }catch(SecretStoreException){
            new SelectionLog(directory, "credentials.log").Write("DPAPI: credential unavailable");
            return null;
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){throw new AiCredentialException(Strings.Ai_CredentialsReadFailed);}
    }
    // AI、翻译、云用的写法（行为不变）：value 为 null 删除；DPAPI 失败抛 AiCredentialException(Ai_CredentialsFailed)，写文件失败抛 AiCredentialException(Ai_CredentialsSaveFailed)。
    internal void Write(string name,string? value)
    {
        try{Store(name,value);}
        catch(SecretStoreException e) when(e.InnerException==null){throw new AiCredentialException(Strings.Ai_CredentialsFailed);}
        catch(SecretStoreException){throw new AiCredentialException(Strings.Ai_CredentialsSaveFailed);}
    }

    /// <summary>
    /// 密钥库用的读法（任务 200 7.2）：区分「没有」和「解不开」。Missing 时 value 为 null；
    /// Unreadable 包括 DPAPI 解不开（别的用户、别的电脑的加密文件、损坏的文件）和读文件失败。不写日志、不抛异常。
    /// </summary>
    internal SecretReadStatus TryRead(string name,out string? value)
    {
        value=null;
        var path=Path.Combine(directory,name);
        byte[] cipher;
        try{
            if(!File.Exists(path))return SecretReadStatus.Missing;
            cipher=File.ReadAllBytes(path);
        }catch(FileNotFoundException){return SecretReadStatus.Missing;}
        catch(DirectoryNotFoundException){return SecretReadStatus.Missing;}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){return SecretReadStatus.Unreadable;}
        byte[] plain;
        try{plain=Transform(cipher,false);}
        catch(SecretStoreException){return SecretReadStatus.Unreadable;}
        try{value=new UTF8Encoding(false,true).GetString(plain);return SecretReadStatus.Ok;}
        catch(DecoderFallbackException){return SecretReadStatus.Unreadable;}
        finally{CryptographicOperations.ZeroMemory(plain);}
    }

    /// <summary>
    /// 写入或删除（value 为 null）。先写 .tmp 再替换，失败抛 SecretStoreException：
    /// DPAPI 失败时 InnerException 为 null；读写文件失败时 InnerException 是原始的 IOException / UnauthorizedAccessException。
    /// </summary>
    internal void Store(string name,string? value)
    {
        var path=Path.Combine(directory,name);
        try{
            if(value==null){File.Delete(path);return;}
            Directory.CreateDirectory(directory);byte[] plain=Encoding.UTF8.GetBytes(value);
            try{byte[] cipher=Transform(plain,true);File.WriteAllBytes(path+".tmp",cipher);File.Move(path+".tmp",path,true);}finally{CryptographicOperations.ZeroMemory(plain);}
        }catch(Exception e) when(e is IOException or UnauthorizedAccessException){throw new SecretStoreException(e.Message,e);}
    }
}
