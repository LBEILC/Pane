// 设置窗口：关于、更新（设计负责人）。从 SettingsView.xaml.cs 按分区拆出（2026-11-06），外壳和公共状态在主文件。
using Pane.Localization;
using System.Reflection;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Pane.Contracts;
using Pane.DesignData;
using Pane.Hosting;
using Pane.Settings;
using Pane.Services.Setup;
using Pane.Views.Controls;
using Windows.Foundation;
using G = Pane.Gestures;

namespace Pane.Views;

public sealed partial class SettingsView
{
    // ================= 关于 =================

    void RenderAbout()
    {
        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? Strings.Update_DevelopmentVersion;
        Group(null,
            Row("Pane", Strings.Settings_About_DescriptionTagline, Chip(app.IsPortable ? $"{version} · {Strings.Settings_About_Portable}" : version)));   // 便携版（143）在版本号旁标出
        if (app.Updates is { } updates) RenderUpdate(updates);
        Group(Strings.Settings_About_Information,
            Row(Strings.Settings_About_License, Strings.Settings_About_LicenseDescription, Button(Strings.Common_Open, "external", () => OpenUrl(SourceUrl))),
            Row(Strings.Settings_About_DataLocation, app.Store.DirectoryPath, Button(Strings.Common_Open, "external", () =>
            {
                var start = new System.Diagnostics.ProcessStartInfo("explorer.exe") { UseShellExecute = false };
                start.ArgumentList.Add(app.Store.DirectoryPath);
                System.Diagnostics.Process.Start(start)?.Dispose();
            })),
            UninstallRow());
        var notices = Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY_NOTICES.md");
        var noticeButton = Button(Strings.Settings_About_ViewAll, "external", () => OpenUrl(notices));
        Enable(noticeButton, File.Exists(notices));
        Group(Strings.Settings_About_Components,
            ListRow("app", Strings.Settings_About_Lucide, Strings.Settings_About_LucideLicense, false),
            ListRow("app", "Windows App SDK", Strings.Settings_About_WinUiLicense, false),
            ListRow("text", "MiSans", Strings.Settings_About_FontLicense, false),
            Row(Strings.Settings_About_AllComponents, Strings.Settings_About_NoticesLocation, noticeButton));
    }

    // 卸载 Pane（2026-11-02，issue 11 / 051）：放在「数据位置」下面，按钮打开卸载程序的窗口（那里再确认、选是否删数据）；开发版灰掉并说明
    FrameworkElement UninstallRow()
    {
        // 便携版（143）：没有卸载程序，删文件夹即可；提醒先关掉写注册表的两项
        if (app.IsPortable) return Row(Strings.Settings_About_PortableRemove, Strings.Settings_About_PortableRemoveDescription);
        bool can = app.CanUninstall;
        var button = Button(Strings.Settings_About_UninstallButton, "trash", app.StartUninstall);
        Enable(button, can);
        return Row(Strings.Settings_About_Uninstall, can ? Strings.Settings_About_UninstallDescription : Strings.Settings_About_UninstallUnavailable, button);
    }

    const string SourceUrl = "https://github.com/LBEILC/Pane";

    static void OpenUrl(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Exception) { }
    }

    // 软件内更新（2026-10-30，023）：状态一行 + 按钮；有新版时下面列出更新内容；「自动更新」开关
    CancellationTokenSource? updateWork;
    bool latestNotesOpen, changelogOpen;
    string? changelogVersion;
    /// <summary>提示条「已更新到 x」点了「查看」：打开关于页时展开更新日志并选中这一版（062）。</summary>
    internal static string? PendingChangelog { get; set; } = Environment.GetEnvironmentVariable("PANE_DESIGN_CHANGELOG");   // 设计预览：直接展开更新日志的某一版

    internal static bool SameVersion(string a, string b) => System.Version.TryParse(a, out var x) && System.Version.TryParse(b, out var y) ? SetupFiles.ReleaseVersion(x) == SetupFiles.ReleaseVersion(y) : a == b;

    // 更新说明（组件库 .release-notes）：按 新增 / 改进 / 修复 分组，小标题带图标，下面是条目；limit 之外收成「还有 N 条」
    FrameworkElement NotesBlock(ReleaseNotes notes, int limit, Action? more)
    {
        var block = new StackPanel { Spacing = 12 };
        int shown = 0;
        foreach (var (kind, glyph, title) in new[] { (ReleaseNoteKind.New, "plus", Strings.Update_KindNew), (ReleaseNoteKind.Improved, "improve", Strings.Update_KindImproved), (ReleaseNoteKind.Fixed, "fix", Strings.Update_KindFixed) })
        {
            var items = notes.Items.Where(i => i.Kind == kind).ToList();
            if (items.Count == 0 || shown >= limit) continue;
            var section = new StackPanel { Spacing = 5 };
            var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 1) };
            head.Children.Add(new PaneIcon { Glyph = glyph, Width = 13, Height = 13, Foreground = GroupTitleProto.Foreground, VerticalAlignment = VerticalAlignment.Center });
            head.Children.Add(new TextBlock { Text = title, FontFamily = GroupTitleProto.FontFamily, FontSize = DescProto.FontSize, FontWeight = GroupTitleProto.FontWeight, Foreground = GroupTitleProto.Foreground });
            section.Children.Add(head);
            foreach (var item in items.Take(limit - shown)) { section.Children.Add(NoteLine(item.Text)); shown++; }
            block.Children.Add(section);
        }
        if (notes.Items.Count > shown && more != null)
        {
            var rest = Button(string.Format(Strings.Update_MoreItems, (object?)(notes.Items.Count - shown)), "chev-d", more);
            rest.HorizontalAlignment = HorizontalAlignment.Left;
            block.Children.Add(rest);
        }
        return block;
    }

    // 一条说明：圆点 + 正文（可选中复制）
    FrameworkElement NoteLine(string text)
    {
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(new TextBlock { Text = "•", FontFamily = SmallProto.FontFamily, FontSize = SmallProto.FontSize, Foreground = DescProto.Foreground });
        var body = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 21, IsTextSelectionEnabled = true, FontFamily = SmallStrongProto.FontFamily, FontSize = SmallStrongProto.FontSize, Foreground = SmallStrongProto.Foreground };
        Grid.SetColumn(body, 1);
        line.Children.Add(body);
        return line;
    }

    // 「新增 3 项、修复 2 项」（关于页更新日志的版本行、呼出时的提示条共用）
    internal static string Summary(ReleaseNotes notes) => string.Join(Strings.Update_SummarySeparator,
        new[] { (ReleaseNoteKind.New, Strings.Update_KindNew), (ReleaseNoteKind.Improved, Strings.Update_KindImproved), (ReleaseNoteKind.Fixed, Strings.Update_KindFixed) }
            .Select(k => (Label: k.Item2, Count: notes.Items.Count(i => i.Kind == k.Item1))).Where(k => k.Count > 0)
            .Select(k => string.Format(Strings.Update_KindCount, (object?)k.Label, (object?)k.Count)));

    // ---------------- 更新源与 Mirror酱 CDK（2026-11-13，docs/design.md「Mirror酱 更新源」；原型 prototype/settings.js 的 renderUpdateSource）----------------
    // 「更新源」分段，切换后立刻重新检查；选 Mirror酱 时就地展开 CDK 一行：输入框默认遮住、眼睛按钮显示，
    // 失焦或回车就保存并带它检查一次（分成规则：新 CDK 第一个带它检查的 app 拿分成），说明文字跟着校验结果变；
    // CDK 出错时多一行原因和「改用 GitHub」（直接把更新源切回 GitHub）。
    const string MirrorUrl = "https://mirrorchyan.com/zh/projects?rid=Pane&source=pane-settings";
    PasswordBox? cdkBox;
    string? cdkDraft;              // 输入框里还没提交的内容：页面重建时放回去
    bool cdkShown, updateRenderPending;
    CancellationTokenSource? sourceCheck;

    // 切换更新源、保存 CDK 后的检查：单独一个取消源，不去取消正在进行的下载（那是 Run 的 updateWork）
    void CheckNow(IUpdateService u)
    {
        sourceCheck?.Cancel();
        sourceCheck = new CancellationTokenSource();
        _ = Guard(u.CheckAsync(sourceCheck.Token));
        static async Task Guard(Task t) { try { await t; } catch (Exception) { } }   // 失败由服务放进 State / Error
    }

    void SaveSource(IUpdateService u, UpdateSource next)
    {
        if (app.Store.Current.Update.Source == next) return;
        // 选 Mirror酱 多出来的 CDK 那一两行、说明跟着换：切换容器 upd-source 交接过渡（PANE-62，原来是展开 / 收起，换 GitHub ↔ Pane 云时说明一帧换掉）
        BeginSwap("upd-source");
        app.Store.Save(app.Store.Current with { Update = app.Store.Current.Update with { Source = next } });
        CheckNow(u);
        Later(0);
    }

    IEnumerable<FrameworkElement> SourceRows(IUpdateService u)
    {
        var source = app.Store.Current.Update.Source;
        // Pane 云（2026-11-24，docs/cloud.md「会员下载加速」）：能力启用时才多这一项；停用了还选着它的按 GitHub 显示（服务也退回 GitHub）
        bool cloudOn = app.Modules.IsActive(ModuleIds.Cloud);
        if (source == UpdateSource.PaneCloud && !cloudOn) source = UpdateSource.GitHub;
        bool mirror = source == UpdateSource.MirrorChyan, cloud = source == UpdateSource.PaneCloud;
        var member = app.Account?.Profile?.Subscription.Status is SubscriptionStatus.Active or SubscriptionStatus.Trial;
        string desc = cloud
            ? !member ? Strings.Update_SourceCloudLocked
              : u.CloudFallback ? u.CloudFallbackReason switch
                {
                    "low_quota" => Strings.Update_CloudFallbackLowQuota,
                    "subscription_required" => Strings.Update_CloudFallbackExpired,
                    "signed_out" => Strings.Update_CloudFallbackSignedOut,
                    _ => Strings.Update_CloudFallbackNetwork,
                }
              : Strings.Update_SourceCloudDescription
            : !mirror ? Strings.Update_SourceGitHubDescription
            : u.CheckedFrom == UpdateOrigin.GitHub && u.State != UpdateState.Checking ? Strings.Update_SourceFellBack : Strings.Update_SourceMirrorDescription;
        (string, string)[] options = cloudOn
            ? [(nameof(UpdateSource.GitHub), "GitHub"), (nameof(UpdateSource.MirrorChyan), Strings.Update_SourceMirror), (nameof(UpdateSource.PaneCloud), Strings.Update_SourceCloud)]
            : [(nameof(UpdateSource.GitHub), "GitHub"), (nameof(UpdateSource.MirrorChyan), Strings.Update_SourceMirror)];
        var seg = Seg(options, source.ToString(), v => SaveSource(u, Enum.Parse<UpdateSource>(v)), swap: "upd-source");
        // 选了 Pane 云但不是会员（或到期、没登录）：给去「账号」的入口
        yield return cloud && (!member || u.CloudFallbackReason is "subscription_required" or "signed_out")
            ? SwapText("upd-source", Row(Strings.Update_Source, desc, Button(member ? Strings.Settings_Account_Renew : Strings.Settings_Account, null, () => ShowSection("account")), seg))
            : SwapText("upd-source", Row(Strings.Update_Source, desc, seg));
        yield return Swap("upd-source", mirror ? MirrorRows(u) : []);
    }

    List<FrameworkElement> MirrorRows(IUpdateService u)
    {
        var status = u.CdkStatus;
        bool known = u.CdkExpires is not null && status is MirrorCdkStatus.Valid or MirrorCdkStatus.Unknown;
        string? desc = status == MirrorCdkStatus.Checking ? Strings.Update_CdkChecking
            : known && u.CdkExpires is { } expires ? ExpiryText(expires)
            : status == MirrorCdkStatus.Unknown ? Strings.Update_CdkUnknown
            : status == MirrorCdkStatus.None ? Strings.Update_CdkNone : null;

        var box = new PasswordBox
        {
            PlaceholderText = Strings.Update_CdkPlaceholder, Width = 220, Height = PaneTokens.ControlMd, Padding = new Thickness(10, 6, 10, 0),
            FontFamily = SmallStrongProto.FontFamily, FontSize = SmallStrongProto.FontSize,
            Password = cdkDraft ?? u.MirrorCdk,
            PasswordRevealMode = cdkShown ? PasswordRevealMode.Visible : PasswordRevealMode.Hidden,   // 不用自带的按住查看，统一用右边的眼睛
        };
        cdkBox = box;
        box.PasswordChanged += (_, _) => cdkDraft = box.Password;
        void Commit()
        {
            cdkDraft = null;
            var value = box.Password.Trim();
            bool changed = value != u.MirrorCdk;
            if (changed) { u.SaveMirrorCdk(value); CheckNow(u); }
            if (changed || updateRenderPending) { updateRenderPending = false; Later(0); }
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
        var wrap = new Border
        {
            Child = box, CornerRadius = new CornerRadius(((CornerRadius)Application.Current.Resources["PaneRadiusControl"]).TopLeft),
            Background = FillProto.Background, BorderBrush = FillProto.BorderBrush, BorderThickness = new Thickness(1),
        };
        Button? eye = null;
        eye = IconButton(cdkShown ? "eye-off" : "eye", cdkShown ? Strings.Update_HideCdk : Strings.Update_ShowCdk, () =>
        {
            cdkShown = !cdkShown;
            box.PasswordRevealMode = cdkShown ? PasswordRevealMode.Visible : PasswordRevealMode.Hidden;
            ((PaneIcon)eye!.Content).Glyph = cdkShown ? "eye-off" : "eye";
            ToolTipService.SetToolTip(eye, cdkShown ? Strings.Update_HideCdk : Strings.Update_ShowCdk);
        });
        var rows = new List<FrameworkElement>
        {
            Row(Strings.Update_MirrorCdk, desc, wrap, eye, Button(known ? Strings.Update_CdkRenew : Strings.Update_CdkGet, "external", () => OpenUrl(MirrorUrl))),
        };
        string? problem = status switch
        {
            MirrorCdkStatus.Expired => Strings.Update_CdkExpired,
            MirrorCdkStatus.Invalid => Strings.Update_CdkInvalid,
            MirrorCdkStatus.QuotaExhausted => Strings.Update_CdkQuotaExhausted,
            MirrorCdkStatus.Mismatched => Strings.Update_CdkMismatched,
            MirrorCdkStatus.Blocked => Strings.Update_CdkBlocked,
            _ => null,
        };
        if (problem != null)
            rows.Add(Row(Strings.Update_CdkProblem, null, Status(false, problem), Button(Strings.Update_UseGitHub, null, () => SaveSource(u, UpdateSource.GitHub))));
        return rows;
    }

    // 「有效期至 2027-01-01」；7 天内到期加上还剩几天
    static string ExpiryText(DateTimeOffset expires)
    {
        int days = (int)Math.Ceiling((expires - DateTimeOffset.Now).TotalDays);
        string date = expires.LocalDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        return days <= 7 ? string.Format(Strings.Update_CdkValidSoon, (object?)date, (object?)Math.Max(days, 0)) : string.Format(Strings.Update_CdkValid, (object?)date);
    }

    void RenderUpdate(IUpdateService u)
    {
        void Run(Func<CancellationToken, Task> work)
        {
            updateWork?.Cancel();
            updateWork = new CancellationTokenSource();
            _ = Guard(work(updateWork.Token));
            static async Task Guard(Task t) { try { await t; } catch (Exception) { } }   // 失败由服务放进 State / Error
        }
        string Ago(DateTimeOffset? t) => t is not { } v ? Strings.Update_NeverChecked
            : DateTimeOffset.Now - v < TimeSpan.FromMinutes(1) ? Strings.Update_JustChecked
            : DateTimeOffset.Now - v < TimeSpan.FromHours(1) ? string.Format(Strings.Update_CheckedMinutesAgo, (object?)((int)(DateTimeOffset.Now - v).TotalMinutes))
            : DateTimeOffset.Now - v < TimeSpan.FromDays(1) ? string.Format(Strings.Update_CheckedHoursAgo, (object?)((int)(DateTimeOffset.Now - v).TotalHours)) : string.Format(Strings.Update_CheckedOn, (object?)(v.LocalDateTime));
        string Size(long b) => $"{b / 1024.0 / 1024:0.#} MB";
        // 选了 Mirror酱 才说从哪边下载（只用 GitHub 时不用说）
        string? Origin() => app.Store.Current.Update.Source == UpdateSource.PaneCloud && app.Modules.IsActive(ModuleIds.Cloud)
            ? u.CloudFallback ? Strings.Update_FromGitHub : Strings.Update_FromCloud
            : app.Store.Current.Update.Source != UpdateSource.MirrorChyan || u.DownloadFrom is not { } from ? null
            : from == UpdateOrigin.MirrorChyan ? Strings.Update_FromMirror : Strings.Update_FromGitHub;
        // 「34.4 MB · 11月12日发布 · 从 Mirror酱 下载」：Mirror酱 查到的没有日期、不带 CDK 时也没有大小，缺哪项不写哪项
        string? ReleaseDetails(UpdateRelease r)
        {
            var parts = new List<string>();
            if (r.SizeBytes > 0) parts.Add(r.Incremental ? string.Format(Strings.Update_IncrementalSize, Size(r.SizeBytes)) : Size(r.SizeBytes));   // 111：补丁写「5.2 MB（增量）」
            if (r.PublishedAt is { } published) parts.Add(string.Format(Strings.Update_ReleasedOn, (object?)(published.LocalDateTime)));
            if (Origin() is { } origin) parts.Add(origin);
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
        var check = Button(u.State == UpdateState.Checking ? Strings.Update_Checking : Strings.Update_CheckNow, "refresh", () => Run(u.CheckAsync));
        Enable(check, u.State is not (UpdateState.Checking or UpdateState.Downloading));
        var rows = new List<FrameworkElement>();
        var latest = u.Latest;
        switch (u.State)
        {
            case UpdateState.Available when latest is not null:
                rows.Add(Row(string.Format(Strings.Update_AvailableVersion, (object?)(latest.Version)), ReleaseDetails(latest),
                    app.IsPortable ? Button(Strings.Update_OpenDownloadPage, "external", () => OpenUrl(latest.PageUrl))   // 便携版只提示，自己下载替换
                                   : Button(Strings.Update_Download, "plus", () => Run(u.DownloadAsync))));
                break;
            case UpdateState.Downloading when latest is not null:
                rows.Add(Row(string.Format(Strings.Update_DownloadingVersion, (object?)(latest.Version)),
                    latest.SizeBytes > 0 ? string.Format(Strings.Update_DownloadProgress, (object?)(u.DownloadProgress), (object?)(Size(latest.SizeBytes))) : Origin(), Chip($"{u.DownloadProgress:P0}")));
                break;
            case UpdateState.Ready when latest is not null:
                rows.Add(Row(string.Format(Strings.Update_ReadyVersion, (object?)(latest.Version)), Strings.Update_InstallDescription,
                    Button(Strings.Update_RestartAndUpdate, "refresh", () => u.InstallAndRestart())));
                break;
            case UpdateState.Failed:
                rows.Add(Row(Strings.Update_Failed, null, Status(false, u.Error ?? Strings.Common_UnexpectedProblem), Button(Strings.Common_Retry, "refresh", () => Run(u.FailedStep == UpdateStep.Download ? u.DownloadAsync : u.CheckAsync))));
                break;
            default:
                rows.Add(Row(u.State == UpdateState.UpToDate ? Strings.Update_UpToDate : Strings.Update_CheckNow, string.Format(Strings.Update_CurrentVersion, (object?)(u.CurrentVersion), (object?)(Ago(u.LastChecked))), check));
                break;
        }
        // 新版本的更新内容（issue 25、062）：服务解析出结构就按 新增 / 改进 / 修复 分组，多于 8 条先露 8 条；旧格式的正文照原来逐行列出
        if (u.State is UpdateState.Available or UpdateState.Downloading or UpdateState.Ready && latest is not null)
        {
            FrameworkElement? block = latest.Details is { Items.Count: > 0 } d ? NotesBlock(d, latestNotesOpen ? int.MaxValue : 8, () => { latestNotesOpen = true; Render(); }) : null;
            if (block == null && latest.Notes.Length > 0)
            {
                var plain = new StackPanel { Spacing = 4 };
                foreach (var line in latest.Notes.Split('\n').Select(l => l.Trim().TrimStart('-', '*', '•').Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).Take(12))
                    plain.Children.Add(NoteLine(line));
                block = plain;
            }
            // 紧接着标题行（上边距 2，同更新日志展开的一版）；没有更新内容（比如 Pane 云源取不到说明）时只有按钮
            var tail = new StackPanel { Spacing = 10, Padding = new Thickness(14, 2, 14, 12) };
            if (block != null) tail.Children.Add(block);
            var link = Button(Strings.Update_ViewOnGitHub, "external", () => OpenUrl(latest.PageUrl));
            link.HorizontalAlignment = HorizontalAlignment.Left;
            tail.Children.Add(link);
            // 和标题行放在同一行里、中间不画分隔线（同更新日志展开的一版）：原来单独一行，分组在上面画了线，「新增」贴在线下只有 2（2026-11-26 用户提）
            if (rows.Count > 0) { var item = new StackPanel(); item.Children.Add(rows[^1]); item.Children.Add(tail); rows[^1] = item; }
            else rows.Add(tail);
        }
        rows.AddRange(SourceRows(u));
        var update = app.Store.Current.Update;
        rows.Add(Row(app.IsPortable ? Strings.Update_AutomaticCheck : Strings.Update_Automatic, app.IsPortable ? Strings.Update_AutomaticCheckDescription : Strings.Update_AutomaticDescription,
            Switch(update.AutoUpdate, v => { app.Store.Save(app.Store.Current with { Update = app.Store.Current.Update with { AutoUpdate = v } }); Render(); })));
        var onStart = Switch(update.InstallOnStartup, v => app.Store.Save(app.Store.Current with { Update = app.Store.Current.Update with { InstallOnStartup = v } }));
        Enable(onStart, update.AutoUpdate);
        if (!app.IsPortable) rows.Add(Row(Strings.Update_InstallOnStartup, Strings.Update_InstallOnStartupDescription, onStart));
        // 更新日志：随安装包带着的历代说明，版本列表，点一行展开那一版（默认展开当前运行的版本）
        if (app.ReleaseHistory is { All.Count: > 0 } history)
        {
            if (PendingChangelog is { } wanted) { PendingChangelog = null; changelogOpen = true; revealKey = "changelog"; changelogVersion = history.Find(wanted)?.Version ?? history.All[0].Version; }
            // 展开 / 收起走组件库的 Reveal / Collapse（2026-11-08 用户反馈没有动画）
            void ToggleChangelog()
            {
                if (changelogOpen) { Collapse("changelog", () => { changelogOpen = false; Render(); }); return; }
                changelogOpen = true; revealKey = "changelog";
                changelogVersion ??= history.Find(u.CurrentVersion)?.Version ?? history.All[0].Version;
                Render();
            }
            designToggles["changelog"] = ToggleChangelog;
            rows.Add(Row(Strings.Update_Changelog, string.Format(Strings.Update_ChangelogDescription, (object?)history.All[^1].Version),
                Button(changelogOpen ? Strings.Common_Collapse : Strings.Update_ChangelogOpen, null, ToggleChangelog)));
            if (changelogOpen) rows.Add(Reveal("changelog", history.All.Select(ChangelogVersion)));
        }
        Group(Strings.Update_Title, rows.ToArray());

        // 一版：版本行 + 展开的说明在同一行里（中间不画分隔线），箭头转 180°
        FrameworkElement ChangelogVersion(ReleaseNotes n)
        {
            bool current = SameVersion(n.Version, u.CurrentVersion), open = changelogVersion == n.Version;
            string key = "changelog:" + n.Version;
            bool opening = open && revealKey == key;
            var label = current ? string.Format(Strings.Update_CurrentTag, (object?)n.Version) : n.Version;
            var desc = n.Date is { } date ? $"{date:yyyy-MM-dd} · {Summary(n)}" : Summary(n);
            var chevron = new PaneIcon { Glyph = "chev-d", Width = 16, Height = 16, Foreground = IconProto.Foreground, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = new RotateTransform { Angle = open && !opening ? 180 : 0 } };
            if (opening) chevron.Loaded += (_, _) => SpinChevron(chevron, 180);
            void Toggle()
            {
                if (open) { SpinChevron(chevron, 0); Collapse(key, () => { changelogVersion = ""; Render(); }); return; }
                changelogVersion = n.Version; revealKey = key; Render();
            }
            var toggle = IconButton("chev-d", open ? Strings.Common_Collapse : Strings.Update_ChangelogOpen, Toggle);
            toggle.Content = chevron;
            var item = new StackPanel();
            item.Children.Add(Row(label, desc, toggle));
            if (open) item.Children.Add(Reveal(key, [new Border { Padding = new Thickness(14, 2, 14, 14), Child = NotesBlock(n, int.MaxValue, null) }]));
            return item;
        }
    }
}
