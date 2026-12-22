using System.Diagnostics;
using System.Text;
using Pane.Contracts;
using Pane.Services.Launcher;
static partial class Program
{
    static async Task FileWindowTests(){
        await IndexStateTests();
        int before=checks;var executor=new FakeExecutor();
        var ipc=new FakeFileIndex(Enumerable.Range(0,123).Select(i=>new FileHit($@"C:\fixture\Test{i:D3}.TXT",$"Test{i:D3}.TXT",FileCategory.Text,12,DateTimeOffset.UnixEpoch.AddDays(-i))).ToArray());var service=new FileSearch(ipc,executor);
        foreach(var pair in FileSearch.Extensions)foreach(var ext in pair.Value.Split(' '))Check(FileSearch.Category("x."+ext.ToUpperInvariant(),false)==pair.Key,"extension "+ext);
        Check(FileSearch.Category("x.txt",true)==FileCategory.Folder&&FileSearch.Category("x.unknown",false)==FileCategory.All,"folder/unknown");
        var page=await service.SearchAsync(new("test",FileCategory.Text,FileSort.Modified),50,50,default);
        Check(ipc.Calls.Single() is {Query:{Text:"test",Category:FileCategory.Text,Sort:FileSort.Modified,Extensions:null,FilesOnly:false},Offset:50,Count:50},"filter paging sort");
        Check(page.Total==123&&page.Items.Count==50&&page.Items[0].Name=="Test050.TXT"&&page.Items[0].Size==12&&page.Items[0].Highlights!.SequenceEqual([new TextSpan(0,4)]),"metadata and highlight");
        ipc.Calls.Clear();page=await service.SearchAsync(new("test",FileCategory.Pdf,FileSort.Relevance),0,1,default);
        Check(page.Total==0&&page.Counts?.Count==12&&page.Counts[FileCategory.All]==123&&page.Counts[FileCategory.Text]==123&&page.Counts[FileCategory.Pdf]==0&&ipc.Calls.Count==1,"counts come with the first page");
        foreach(string syntax in new[]{@"x\y","*.txt","ext:png"}){await service.SearchAsync(new(syntax,FileCategory.All,FileSort.Relevance),0,5,default);Check(ipc.Calls.Last().Query.Text==syntax,"syntax passes through");}
        Check((await service.SearchAsync(new("",FileCategory.All,FileSort.Relevance),0,50,default)).Total==0,"empty");
        ipc.Unavailable=true;try{await service.SearchAsync(new("uncached",FileCategory.All,FileSort.Relevance),0,50,default);Check(false,"unavailable");}catch(FileSearchUnavailableException){Check(true,"unavailable");}
        using(var cancelled=new CancellationTokenSource()){cancelled.Cancel();try{await service.SearchAsync(new("test",FileCategory.All,FileSort.Relevance),0,50,cancelled.Token);Check(false,"cancel");}catch(OperationCanceledException){Check(true,"cancel");}}
        await service.OpenAsync(@"C:\fixture.txt",default);await service.RevealAsync(@"C:\fixture.txt",default);Check(executor.Calls.Count==2,"file executor");
        string dir=Path.Combine(Path.GetTempPath(),"pane021-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        try{
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            foreach(var (name,encoding) in new[]{("utf8",Encoding.UTF8),("utf16",Encoding.Unicode),("utf16be",Encoding.BigEndianUnicode),("gbk",Encoding.GetEncoding(936))}){
                string path=Path.Combine(dir,name+".txt");await File.WriteAllTextAsync(path,"中文测试\nsecond",encoding);
                var sw=Stopwatch.StartNew();var preview=await service.PreviewAsync(new(path,name,FileCategory.Text,null,null),default);
                Console.WriteLine($"preview {name} ms={sw.Elapsed.TotalMilliseconds:F3}");Check(preview.TextHead=="中文测试\nsecond","preview "+name);
            }
            string binary=Path.Combine(dir,"binary.txt");await File.WriteAllBytesAsync(binary,[0,1,2,3,255]);
            var timer=Stopwatch.StartNew();Check((await service.PreviewAsync(new(binary,"binary",FileCategory.Text,null,null),default)).TextHead==null,"binary");Console.WriteLine($"preview binary ms={timer.Elapsed.TotalMilliseconds:F3}");
            string longFile=Path.Combine(dir,"long.txt");await File.WriteAllTextAsync(longFile,new string('中',1000000));
            timer.Restart();Check((await service.PreviewAsync(new(longFile,"long",FileCategory.Text,null,null),default)).TextHead?.Length==4000,"long bounded");Console.WriteLine($"preview long ms={timer.Elapsed.TotalMilliseconds:F3}");
            await File.WriteAllLinesAsync(longFile,Enumerable.Range(0,100).Select(i=>i.ToString()));
            Check((await service.PreviewAsync(new(longFile,"long",FileCategory.Text,null,null),default)).TextHead!.Split('\n').Length==40,"40 lines");
            string png=Path.Combine(dir,"image.png");byte[] header=[137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82,0,0,2,128,0,0,1,224];await File.WriteAllBytesAsync(png,header);
            timer.Restart();var image=await service.PreviewAsync(new(png,"image",FileCategory.Image,null,null),default);Check(image.ImageWidth==640&&image.ImageHeight==480,"header only PNG");Console.WriteLine($"preview image ms={timer.Elapsed.TotalMilliseconds:F3}");
            foreach(var (format,data,w,h) in new (string,byte[],int,int)[]{
                ("gif",[71,73,70,56,57,97,10,0,20,0],10,20),
                ("ico",[0,0,1,0,1,0,0,32],256,32),
                ("svg",Encoding.UTF8.GetBytes("<svg width='640' height='480'/>"),640,480),
                ("tiff",[73,73,42,0,8,0,0,0,2,0,0,1,3,0,1,0,0,0,10,0,0,0,1,1,4,0,1,0,0,0,20,0,0,0],10,20),
                ("jpeg",[255,216,255,192,0,7,8,0,20,0,10],10,20),
                ("avif",[0,0,0,12,102,116,121,112,97,118,105,102,0,0,0,20,105,115,112,101,0,0,0,0,0,0,0,10,0,0,0,20],10,20)
            }){
                await File.WriteAllBytesAsync(png,data);var result=await service.PreviewAsync(new(png,format,FileCategory.Image,null,null),default);
                Check(result.ImageWidth==w&&result.ImageHeight==h,"image header "+format);
            }

            timer.Restart();Check((await service.PreviewAsync(new(dir,"folder",FileCategory.Folder,null,null),default)).FolderItems==7,"folder");Console.WriteLine($"preview folder ms={timer.Elapsed.TotalMilliseconds:F3}");
            Console.WriteLine($"file-window assertions={checks-before}");
        }finally{TestTemp.Delete(dir, "pane021-");}
    }
    static async Task IndexStateTests(){
        var index=new FakeFileIndex([]){Building=true};var service=new FileSearch(index,new FakeExecutor());
        try{await service.SearchAsync(new("fixture",FileCategory.All,FileSort.Modified),0,10,default);Check(false,"building without hits");}
        catch(FileSearchUnavailableException error){Check(error.Message==string.Format(Pane.Localization.Strings.Launcher_FileIndexBuilding,0),"building message");}
        var part=new FakeFileIndex([FixtureHit(@"C:\a\fixture.txt")]){Building=true};
        Check((await new FileSearch(part,new FakeExecutor()).SearchAsync(new("fixture",FileCategory.All,FileSort.Relevance),0,10,default)).Total==1,"partial results while building");
        var launcher=new LauncherFileSearch(index);int changed=0;launcher.Changed+=(_,_)=>changed++;
        Check((await launcher.SearchAsync("fixture",10,default)).Count==0&&launcher.State==FileSearchState.Building,"launcher stays silent");
        index.Building=false;await launcher.RefreshAsync(default);
        Check(launcher.State==FileSearchState.Ready&&changed==1&&index.Warmed==1,"refresh warms the index and reports the state");
        await launcher.RebuildAsync(default);Check(index.Rebuilt==1&&(await launcher.SearchAsync("x",10,default)).Count==0,"rebuild; one character is skipped");
        int started=0,stopped=0;var shared=new NativeFileIndex("",()=>started++,()=>stopped++);
        shared.Release("folder-jump");shared.Acquire("launcher");shared.Release("folder-jump");Check(started==1&&stopped==0,"stopping a module that never started keeps the index running");
        shared.Acquire("folder-jump");shared.Acquire("launcher");shared.Release("launcher");shared.Release("launcher");Check(started==1&&stopped==0,"still used by the other module");
        shared.Release("folder-jump");Check(stopped==1,"last user stops the index");shared.Dispose();Check(stopped==1,"dispose after stop");shared.Acquire("launcher");shared.Dispose();shared.Dispose();Check(started==2&&stopped==2,"dispose stops once");
        Check(NativeFileIndex.CategoryTable.Split('|').Length==(int)FileCategory.Program-1&&NativeFileIndex.CategoryTable.StartsWith("doc docx")&&NativeFileIndex.CategoryTable.EndsWith("appx msix"),"category table order");
    }
    // 真实索引：第一次会列一遍全盘。--file-index <目录>
    static async Task FilePerformance(){
        string dir=Path.Combine(Path.GetTempPath(),"pane021-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        var args=Environment.GetCommandLineArgs();int at=Array.IndexOf(args,"--file-index");
        using var index=new NativeFileIndex(at>0?args[at+1]:Path.Combine(TestResults.NewDirectory("file-index-"),"index"));
        try{
            var timer=Stopwatch.StartNew();index.Acquire("test");
            while(index.Status.State==FileSearchState.Building&&timer.Elapsed<TimeSpan.FromMinutes(4))await Task.Delay(50);
            Console.WriteLine($"index state={index.Status.State} items={index.Status.Items} readyMs={timer.ElapsedMilliseconds}");
            for(int i=0;i<70;i++)await File.WriteAllTextAsync(Path.Combine(dir,$"{Path.GetFileName(dir)}-fixture-{i:D3}.txt"),"fixture");
            string query=Path.GetFileName(dir)+"-fixture-";var service=new FileSearch(index,new FakeExecutor());var files=new LauncherFileSearch(index);
            timer.Restart();FilePage page;do{await Task.Delay(20);page=await service.SearchAsync(new(query,FileCategory.All,FileSort.Relevance),0,50,default);}while(page.Total<70&&timer.Elapsed<TimeSpan.FromSeconds(30));
            Console.WriteLine($"new files visible after {timer.ElapsedMilliseconds} ms");
            if(page.Total!=70||page.Items.Count!=50||page.Counts?[FileCategory.Text]!=70)throw new Exception($"real fixture total={page.Total}, rows={page.Items.Count}");
            var second=await service.SearchAsync(new(query,FileCategory.Text,FileSort.Modified),50,50,default);
            if(second.Items.Count!=20||second.Total!=70||second.Items.Any(h=>h.Size!=7||h.Modified==null)||!second.Items.Select(h=>h.Modified).SequenceEqual(second.Items.Select(h=>h.Modified).OrderDescending()))throw new Exception("real paging metadata");
            // 对话框搜索接真实索引：先文件夹后文件，按对话框的文件类型筛
            var dialog=new Pane.Services.DialogSearchService(index);string name=Path.GetFileName(dir);
            var open=await dialog.SearchAsync(name,new(1,0,0,0,0,true,false,false,["txt"],null),12,default);
            if(open.Total!=71||open.Items.Count!=13||open.Items[0].Path!=dir||open.Items.Skip(1).Any(h=>h.Category!=FileCategory.Text))throw new Exception($"dialog total={open.Total}, rows={open.Items.Count}");
            var pick=await dialog.SearchAsync(name,new(1,0,0,0,0,true,false,false,null,null,true),12,default);
            var other=await dialog.SearchAsync(name,new(1,0,0,0,0,true,false,false,["png"],null),12,default);
            if(pick.Total!=1||pick.Items.Single().Path!=dir||other.Total!=1)throw new Exception($"dialog folders={pick.Total}, png={other.Total}");
            Console.WriteLine("dialog search on the real index ok");
            foreach(var q in new[]{"as","report","图片","index.js","qzxpv125nomatch",query}){
                var window=new List<double>();var launcher=new List<double>();
                for(int i=0;i<200;i++){
                    long start=Stopwatch.GetTimestamp();await service.SearchAsync(new(q,FileCategory.All,FileSort.Relevance),0,50,default);window.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    start=Stopwatch.GetTimestamp();await files.SearchAsync(q,3,default);launcher.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                window.Sort();launcher.Sort();Console.WriteLine($"{q}: window median={window[100]:F3} p99={window[197]:F3} ms; launcher median={launcher[100]:F3} p99={launcher[197]:F3} ms");
            }
        }finally{TestTemp.Delete(dir,"pane021-");}
    }
}
