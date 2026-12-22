using Pane.Contracts;
using Pane.Services;
using Pane.Services.Launcher;
using Pane.Settings;

static partial class Program
{
    static async Task RankingTests125()
    {
        await DialogSearchTests();
        await FolderListing120Tests();
        static FileHit Hit(string path) => FixtureHit(path);
        var expected=Hit(@"D:\AIPrototype");
        var sessions=Enumerable.Range(1,5).Select(i=>Hit(@"C:\Users\你\.dsh\sessions\--C-Users-你-AppData-Local-Temp-worker-D--AIPrototype-sample-"+i))
            .Append(Hit(@"C:\Users\你\.finch\sessions\--D--AIPrototype-sample--")).ToArray();
        string root=TestResults.NewDirectory("125-");
        var picked=Hit(Path.Combine(root,".dsh","--AIPrototype-test"));
        Directory.CreateDirectory(picked.Path);
        var ipc=new FakeFileIndex([..sessions,picked,expected]);
        var store=new SettingsStore(root,Defaults());
        SearchMemory? memory=null;
        var files=new LauncherFileSearch(ipc,()=>memory);
        using var search=new LauncherSearch(store,new Index076([]),files,new FakeExecutor(),new Environment037(),new Process037(),actionPlatform:new ActionPlatform());
        await search.Indexing;
        memory=search.SearchMemory;
        var window=new FileSearch(ipc,new FakeExecutor(),memory:()=>memory);
        var dialog=new DialogSearchService(ipc,memory:()=>memory);
        async Task First(string q,string path)
        {
            var page=await window.SearchAsync(new(q,FileCategory.All,FileSort.Relevance),0,50,default);
            var bar=await dialog.SearchAsync(q,null,8,default);
            var launch=await files.SearchAsync(q,8,default);
            Check(page.Items.Count==8 && bar.Items.Count==8 && launch.Count==8 && ((LauncherFileRows)launch).Total==8,"三处完整候选");
            Check(page.Items[0].Path==path && bar.Items[0].Path==path && launch[0].Id=="file:"+path,"三处第一条 "+q);
        }
        await First("AIPro",expected.Path);
        foreach (string excluded in new[]{" ","bd 天气",">dir","1+2","https://example.com",@"D:\fixture"})
            memory.RecordFile(excluded,picked.Path);
        Check(memory.Count==0,"特殊输入不记");
        memory.RecordFile(" AIPro ",picked.Path);
        await First("aipro",picked.Path);
        await First("aip",picked.Path);
        Check((await search.SearchAsync("aipro",default)).Preferred=="file:"+picked.Path,"121 最佳");
        store.Update(s=>s with{Launcher=s.Launcher with{LearnSelections=false}});
        memory.RecordFile("other",picked.Path);
        Check(memory.Count==1,"关闭时不记");
        await First("aipro",expected.Path);

        string[] byTier=[@"D:\AIPro",@"D:\AIPrototype",@"D:\a-AIPro",@"D:\MyAIPro",@"D:\Temp\AIPrototype",@"D:\xaiprox"];
        var ranked=FakeFileIndex.Rank(byTier.Reverse().Select(Hit),"AIPro");
        Check(ranked.Select(h=>h.Path).SequenceEqual(byTier) || ranked.Select(h=>h.Path).SequenceEqual(
            new[]{byTier[0],byTier[1],byTier[3],byTier[2],byTier[4],byTier[5]}),"分档与杂项降权");
        var multi=FakeFileIndex.Rank(new[]{@"D:\xaipro-tag",@"D:\tag-AIPro",@"D:\AIPro tag",@"D:\tag"}.Select(Hit),"AIPro tag");
        Check(multi.Select(h=>h.Name).SequenceEqual(["AIPro tag","tag-AIPro","xaipro-tag","tag"]) &&
            FileRanking.Highlight(multi[1],"AIPro tag").Highlights!.SequenceEqual([new TextSpan(4,5),new TextSpan(0,3)]),"整串优先、分词取最低档和高亮");
        Check(FileRanking.Highlight(Hit(@"D:\xpro-Pro"),"pro").Highlights!.Single()==new TextSpan(5,3),"高亮第二处词首");
        var newer=Hit(@"D:\q12") with{Modified=DateTimeOffset.UtcNow};
        var older=Hit(@"D:\q11") with{Modified=DateTimeOffset.UnixEpoch};
        Check(FakeFileIndex.Rank([older,newer],"q")[0].Path==newer.Path,"最近修改");
        Check(FakeFileIndex.Rank(new[]{@"D:\深\q123",@"D:\q123",@"D:\q1"}.Select(Hit),"q").Select(h=>h.Path)
            .SequenceEqual([@"D:\q1",@"D:\q123",@"D:\深\q123"]),"浅路径和短名字");
        var rows=Enumerable.Range(0,1000).Select(i=>Hit(@"D:\"+(i<500?"x":"")+"proj"+i+(i%3==0?".txt":i%3==1?".pdf":""))
            with{Modified=DateTimeOffset.UnixEpoch.AddMinutes(-i)}).ToArray();
        ipc=new FakeFileIndex(rows);
        window=new FileSearch(ipc,new FakeExecutor());
        FileQuery all=new("proj",FileCategory.All,FileSort.Relevance);
        async Task<string[]> Page(int offset)
        {
            var page=await window.SearchAsync(all,offset,50,default);
            Check(page.Total==1000 && page.Items.Count==50,"页长和总数");
            return page.Items.Select(h=>h.Path).ToArray();
        }
        var later=await Page(300);
        var early=await Page(50);
        var paths=new List<string>();
        for(int i=0;i<1000;i+=50) paths.AddRange(await Page(i));
        Check(paths.ToHashSet().SetEquals(rows.Select(h=>h.Path)) && paths.Count==1000,"完整去重分页");
        Check(early.SequenceEqual(paths.Skip(50).Take(50)) && later.SequenceEqual(paths.Skip(300).Take(50))
            && (await Page(800)).SequenceEqual(paths.Skip(800).Take(50)),"乱序取页");
        foreach(bool foldersOnly in new[]{true,false})
        {
            var page=await window.SearchAsync(all with{Extensions=["txt"],FoldersOnly=foldersOnly},0,50,default);
            var bar=await new DialogSearchService(ipc).SearchAsync("proj",new(1,0,0,0,0,true,false,false,["txt"],null,foldersOnly),3,default);
            Check(page.Total==(foldersOnly?333:667) && page.Counts![FileCategory.All]==page.Total &&
                page.Counts[FileCategory.Folder]==333 && page.Counts[FileCategory.Pdf]==0 && page.Counts[FileCategory.Text]==(foldersOnly?0:334),"筛选后的分类计数");
            Check(bar.Total==page.Total && bar.Items.Count==(foldersOnly?8:11) && bar.Items.Take(8).All(h=>h.Category==FileCategory.Folder),"对话框总数和文件夹条件");
        }
        // 选过的文件排最前，后面每一页都跳过它，不重复也不遗漏
        var pickedRows=Enumerable.Range(0,120).Select(i=>Hit(@"D:\deep\AIPro-"+i)).Append(picked).ToArray();
        store.Update(s=>s with{Launcher=s.Launcher with{LearnSelections=true}});
        memory.RecordFile("aipro",picked.Path);
        window=new FileSearch(new FakeFileIndex(pickedRows),new FakeExecutor(),memory:()=>memory);
        var pinned=new List<string>();
        for(int i=0;i<150;i+=50)pinned.AddRange((await window.SearchAsync(new("AIPro",FileCategory.All,FileSort.Relevance),i,50,default)).Items.Select(h=>h.Path));
        Check(pinned.Count==121&&pinned[0]==picked.Path&&pinned.ToHashSet().SetEquals(pickedRows.Select(h=>h.Path)),"选过的在最前，分页不重复");
        Check((await window.SearchAsync(new("AIPro",FileCategory.All,FileSort.Relevance),100,50,default)).Items.Select(h=>h.Path).SequenceEqual(pinned.Skip(100)),"直接取后面的页");
        Check((await window.SearchAsync(new("AIPro",FileCategory.Pdf,FileSort.Relevance),0,50,default)).Items.Count==0,"选过的也要符合分类");
        Console.WriteLine($"125 assertions={checks}");
    }
}
