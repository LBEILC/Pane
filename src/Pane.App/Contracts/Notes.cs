// 备忘录（2026-11-25，第一期「随手记」）：界面和备忘录存储之间的接口。归设计负责人定义，工程照着实现（任务 123；同步 124）。
// 交互见 docs/design.md「备忘录」，原型 prototype/memo.html。
namespace Pane.Contracts;

/// <summary>
/// 一条备忘录。Id：16 字节随机数的 base64url（22 个字符），同步时就是记录 id。Text：正文，第一行就是标题。
/// Created / Modified：创建、最后修改时间（只在正文、固定或标签变了时更新）。From：同步冲突时另存出来的副本，写来源电脑名；其余为 null。
/// </summary>
public sealed record Note(string Id, string Text, bool Pinned, DateTimeOffset Created, DateTimeOffset Modified, string? From = null)
{
    /// <summary>标签名（2026-11-26，任务 144）：顺序 = 打上的先后，写法以标签定义为准。记在索引里，不写进 .md 正文。</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>标题：第一行去掉开头的 # 和首尾空白；为空时界面显示「无标题」。</summary>
    public string Title
    {
        get
        {
            int end = Text.IndexOf('\n');
            return (end < 0 ? Text : Text[..end]).TrimStart('#').Trim();
        }
    }
}

/// <summary>备忘录的标签定义（任务 144）：名字、色点 1～6（null = 不带色点，同剪贴板的 TagColors）。和剪贴板标签是两套。</summary>
public sealed record NoteTag(string Name, int? Color);

/// <summary>搜索结果：Snippet 是正文里命中处前后的一段（命中在标题时是正文开头），高亮按 UTF-16 下标。</summary>
public sealed record NoteMatch(Note Note, IReadOnlyList<TextSpan>? TitleHighlights, string Snippet, IReadOnlyList<TextSpan>? SnippetHighlights);

/// <summary>
/// 备忘录存储：每条一个 .md 文件（只有正文），放在备忘录文件夹（198 起单独选，见 IMemoLocation；默认 &lt;数据目录&gt;\备忘录），固定、时间等记在同目录的隐藏索引里。
/// 方法都可以在界面线程调用：读的直接返回内存里的；写盘放后台、不阻塞。
/// </summary>
public interface INoteStore
{
    /// <summary>全部备忘录：固定的在前，再按 Modified 新的在前。</summary>
    IReadOnlyList<Note> All { get; }

    /// <summary>列表变了（外部编辑器改了文件、同步进来、别处「存为备忘录」）。可能在后台线程触发，界面自己切回 UI 线程。</summary>
    event EventHandler? Changed;

    /// <summary>新建一条并写盘（正文不能全是空白，否则抛 ArgumentException）。窗口里新建的空白备忘录由界面先放在内存里，第一次有字时才调这个。</summary>
    Note Add(string text);

    /// <summary>
    /// 新建一条并带上标签（任务 144）：剪贴板「存为备忘录」、按某个标签筛选时新建。<paramref name="tags"/> 里还没有定义的名字按
    /// <paramref name="colors"/> 给的色点新建（没给就不带色点）；已有同名定义（不分大小写）的直接用，不改它的色点。
    /// </summary>
    Note Add(string text, IReadOnlyList<string> tags, IReadOnlyDictionary<string, int?>? colors = null) => Add(text);

    /// <summary>改正文。内容没变时什么都不做；变了更新 Modified、写盘、标题变了顺便改文件名。返回最新的；这条已经不在了返回 null。</summary>
    Note? Update(string id, string text);

    void SetPinned(string id, bool pinned);

    // ---------------- 标签（2026-11-26，任务 144；交互见 docs/design.md「备忘录标签」） ----------------

    /// <summary>全部标签定义，按新建先后。</summary>
    IReadOnlyList<NoteTag> Tags => [];

    /// <summary>
    /// 整体替换这一条的标签。名字两端去空白、去重（不分大小写，以定义里的写法为准）；还没有定义的名字自动新建（Color = null，排最后）。
    /// 标签变了更新 Modified、写索引（正文文件不动）。这条已经不在了什么也不做。
    /// </summary>
    void SetTags(string id, IReadOnlyList<string> tags) { }

    /// <summary>
    /// 新建一个标签定义（选标签时「从剪贴板标签添加」：同名同色复制过来；「新建标签「xx」」：Color = null；
    /// 设置 → 备忘录 →「标签」的「新建标签」也走这里，198）。
    /// 已有同名（不分大小写）时什么也不做、返回已有的那个；名字为空或超过 30 字抛 ArgumentException（Message 给用户看）。
    /// </summary>
    NoteTag CreateTag(string name, int? color) => new(name, color);

    /// <summary>改名、改色点（设置 → 备忘录 →「标签」）。新名字和别的标签重名时抛 ArgumentException（Message 给用户看）；备忘录上的名字跟着改。</summary>
    void UpdateTag(string name, string newName, int? color) { }

    /// <summary>删除标签：只从所有备忘录上去掉这个名字，备忘录不删。</summary>
    void DeleteTag(string name) { }

    /// <summary>删除：文件放进系统回收站。</summary>
    void Delete(string id);

    /// <summary>撤销删除（界面的撤销条，5 秒内）：按原 id、原内容、原时间写回。</summary>
    void Restore(Note note);

    /// <summary>
    /// 搜标题和正文（不分大小写；标题另认拼音全拼 / 首字母），标题命中的在前，再按修改时间。
    /// 2026-11-26（任务 144）：query 里 # 开头的词按标签开头匹配（不分大小写，几个都要满足），其余词照常搜；只有 #词 时按 All 的顺序给出这些标签下的全部。
    /// </summary>
    IReadOnlyList<NoteMatch> Search(string query, int max);

    /// <summary>当前备忘录文件夹的完整路径（设置里显示、「打开文件夹」用）；搬迁后变成新文件夹（198）。</summary>
    string Folder { get; }

    /// <summary>重新扫描文件夹（打开窗口时调）：外部改过、新加、删掉的文件对上之后发 Changed。在后台做，不阻塞。</summary>
    void Refresh();

    /// <summary>
    /// 在末尾追加一段（任务 200，Agent 的 memo append）：和原文之间空一行，更新 Modified、写盘、触发 Changed，返回最新的。
    /// 这条不在了返回 null。备忘录窗口正在编辑这条且有未保存的修改时抛 <see cref="NoteBusyException"/>。超出长度上限抛 ArgumentException。
    /// </summary>
    Note? Append(string id, string text) => throw new NotSupportedException();
}

/// <summary>备忘录窗口正在编辑这条（有未保存的修改），追加会被覆盖（任务 200）。</summary>
public sealed class NoteBusyException(string id) : Exception(id) { public string NoteId { get; } = id; }

/// <summary>
/// 备忘录窗口告诉存储哪条正有未保存的修改（任务 200）。界面实现：打开某条且有改动未写盘时登记，写盘或切走时撤销。
/// 存储在 Append 前查询。
/// </summary>
public interface INoteEditing
{
    bool HasUnsavedEdits(string id);
}
