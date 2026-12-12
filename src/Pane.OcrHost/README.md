# 截图离线 OCR 制包

基础应用的构建不依赖此目录。制包使用 Windows x64、Visual Studio 2022 的 x64 C++ 工具链和 Python 3 标准库。在仓库根运行下列命令。首次使用时，脚本会从 NuGet 和 PyPI 取得固定发行归档。两个输入都要通过脚本内置的 SHA-256 校验。

~~~powershell
.\src\Pane.OcrHost\package.ps1 -Inputs .\docs\research\refs\ocr-tests -OutputDirectory .\out\ocr -Fetch
dotnet run --project .\tests\Pane.Ocr.Tests\Pane.Ocr.Tests.csproj -c Release
~~~

输出包含引擎 ZIP、模型 ZIP 和描述这两个归档的 catalog.json。两个 ZIP 内都有 SHA256SUMS.txt 和各自的第三方许可。文件的时间戳、条目顺序和压缩级别固定。复现冻结的 EXE 还需要相同的 MSVC 版本。测试可以通过 PANE_OCR_TEST_ASSETS 指向已经制好的 ZIP 目录。

打包工具只在传入 -Freeze 时更新客户端内置清单。变更已发行资产时应递增包版本、重新构建与测试，并将两个归档原样发布到清单中该版本的 GitHub Release 和官网镜像。客户端只从嵌入资源取得目录和摘要。

辅助进程使用 Windows 11 x64、系统目录内的 Visual C++ 运行库和按需引擎中的 ORT CPU 1.23.2。父进程校验并锁定原生组件和三份模型，以 Job Object 管理生命周期。匿名管道先做就绪握手，再传协议标识、请求 ID、宽、高、字节数和 BGRA。返回同一 ID、行数、行框、置信度及有长度的 UTF-8 行文本。请求取消、超时或包操作会关闭对应进程，图片和结果只在进程内存及管道中流转。
