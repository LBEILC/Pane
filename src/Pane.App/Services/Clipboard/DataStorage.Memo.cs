using System.Security.Cryptography;
using Microsoft.VisualBasic.FileIO;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Memo;
using Pane.Settings;

namespace Pane.Services.Clipboard;

internal sealed partial class DataStorage
{
    MemoLocation memoLocation;
    public MemoLocation Memo
    {
        get
        {
            var current = Volatile.Read(ref memoLocation);
            if (current.IsDefault || StorageLocation.Available(current.Path)) return current;
            MemoLocation next;
            lock (settings.StorageSync)
            {
                if (!ReferenceEquals(current,memoLocation)) return memoLocation;
                next=StorageLocation.ResolveMemo(settings.DirectoryPath,settings.Current.Storage);
                Volatile.Write(ref memoLocation,next);
            }
            if (next.Unavailable)
            {
                NotesMoved?.Invoke();
                OnChanged();
            }
            return next;
        }
    }

    internal Action<string> RecycleMemo { get; init; } = path =>
        FileSystem.DeleteFile(path,UIOption.OnlyErrorDialogs,RecycleOption.SendToRecycleBin,UICancelOption.ThrowException);

    string MemoTarget(string? folder,bool reuse)
    {
        string standard = Path.Combine(settings.DirectoryPath,NoteDisk.DirectoryName);
        if (folder == null) return standard;
        try
        {
            if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\") || folder.StartsWith("//"))
                throw new IOException();
            string real = Path.TrimEndingDirectorySeparator(StorageLocation.ResolvePath(folder));
            if (real.Equals(StorageLocation.ResolvePath(standard),StringComparison.OrdinalIgnoreCase)) return standard;
            if (new DriveInfo(Path.GetPathRoot(real)!).DriveType != DriveType.Fixed ||
                real.Equals(StorageLocation.ResolvePath(settings.DirectoryPath),StringComparison.OrdinalIgnoreCase) ||
                SystemDirectories.Concat([InstallDirectory,StorageRecovery.Root(settings.DirectoryPath),Pending(settings.DirectoryPath)]).Any(p => StorageLocation.Within(real,StorageLocation.ResolvePath(p))))
                throw new IOException();
            // 旧版自定义目录就在图片目录下，允许在原盘恢复后重新使用。
            foreach (var root in new[]{Path.Combine(settings.DirectoryPath,"clipboard"),LargeFiles.Path,LargeFiles.Configured}.OfType<string>())
            {
                string images = Directory.Exists(root) ? StorageLocation.ResolvePath(root) : Path.GetFullPath(root);
                if (StorageLocation.Within(real,images) && !(reuse &&
                    real.Equals(Path.Combine(images,NoteDisk.DirectoryName),StringComparison.OrdinalIgnoreCase)))
                    throw new IOException();
            }
            var ancestor = new DirectoryInfo(real);
            while (!ancestor.Exists) ancestor = ancestor.Parent ?? throw new DirectoryNotFoundException();
            StorageLocation.Probe(ancestor.FullName);
            if (File.Exists(real)) throw new IOException();
            return real;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new DataStorageException(Strings.Data_MoveTargetInvalid,e);
        }
    }

    public Task<MemoFolderCheck> CheckMemoFolderAsync(string folder,CancellationToken cancellationToken) => Task.Run(() =>
    {
        try
        {
            string target = MemoTarget(folder,false);
            var indexed = File.Exists(Path.Combine(target,NoteDisk.Index)) ? NoteDisk.ReadIndex(target) : [];
            var known = indexed.Select(r => r.FileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int count = NoteDisk.Bodies(target).Count(f => { cancellationToken.ThrowIfCancellationRequested(); return !known.Contains(f.Name); });
            return new MemoFolderCheck(null,count);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { return new MemoFolderCheck(e is DataStorageException ? e.Message : Strings.Data_MoveTargetInvalid,0); }
    },cancellationToken);

    public Task MoveMemoAsync(string? folder,IProgress<double>? progress,CancellationToken cancellationToken) =>
        MoveNotes(folder,false,progress,cancellationToken);

    public Task ReuseMemoAsync(IProgress<double>? progress,CancellationToken cancellationToken) =>
        MoveNotes(null,true,progress,cancellationToken);

    Task MoveNotes(string? folder,bool reuse,IProgress<double>? progress,CancellationToken token) => Task.Run(async () =>
    {
        await operation.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (FlushNotes is {} flush) await flush().WaitAsync(token).ConfigureAwait(false);
            lock (settings.StorageSync)
            {
                var previous = Memo;
                if (reuse)
                {
                    folder = previous.Configured;
                    if (folder == null || !StorageLocation.Available(folder)) throw new DataStorageException(Strings.Data_ReuseUnavailable);
                }
                string target = MemoTarget(folder,reuse);
                string fallback = Path.Combine(settings.DirectoryPath,NoteDisk.DirectoryName);
                string? configured = target.Equals(fallback,StringComparison.OrdinalIgnoreCase) ? null : target;
                token.ThrowIfCancellationRequested();
                settings.CommitStorage(s => s with { MemoDirectory=configured,MemoSeparate=true },save =>
                {
                    if (StorageLocation.ResolvePath(previous.Path).Equals(StorageLocation.ResolvePath(target),StringComparison.OrdinalIgnoreCase)) save();
                    else MergeMemoFolder(previous.Path,target,save,progress,token);
                });
                Volatile.Write(ref memoLocation,new(target,configured==null,configured,false));
            }
            NotesMoved?.Invoke();
            if (FlushNotes is {} refreshed) await refreshed().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (DataStorageException) { throw; }
        catch (Exception e) { throw new DataStorageException(string.Format(Strings.Data_MoveFailed,Reason(e)),e); }
        finally { operation.Release(); }
        settings.NotifyStorageChanged();
        OnChanged();
        try { progress?.Report(1); } catch (Exception) { }
    },token);

    void MergeMemoFolder(string source,string target,Action save,IProgress<double>? progress,CancellationToken token)
    {
        string data = settings.DirectoryPath;
        var incoming = NoteDisk.ScanIndex(source);
        var existing = NoteDisk.ScanIndex(target);
        var merged = existing.Rows.ToDictionary(r => r.Id);
        bool create = !Directory.Exists(target);
        var occupied = (create ? [] : Directory.GetFileSystemEntries(target)).Select(Path.GetFileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var copies = new List<StorageMoveFile>();
        var retired = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 提交前为每份冲突正文保留可核对、可恢复的副本。
        void Retire(string path)
        {
            retired.Add(path);
            copies.Add(new(path,StorageRecovery.RollbackCopy(data)));
        }
        foreach (var row in incoming.Rows)
        {
            token.ThrowIfCancellationRequested();
            string body = Path.Combine(source,row.FileName);
            if (merged.TryGetValue(row.Id,out var prior))
            {
                if (prior.Modified >= row.Modified) { Retire(body); continue; }
                Retire(Path.Combine(target,prior.FileName));
            }
            string name = row.FileName;
            if (occupied.Contains(name))
                name = NoteDisk.FileName(new Note(row.Id,File.ReadAllText(body),row.Pinned,row.Created,row.Modified,row.From),occupied.Contains);
            occupied.Add(name);
            copies.Add(new(body,Path.Combine(target,name)));
            merged[row.Id] = row with { FileName=name };
        }

        string sourceIndex = Path.Combine(source,NoteDisk.Index);
        StorageRecovery.Begin(data,copies.ToArray(),sourceIndex,Path.Combine(target,NoteDisk.Index));
        try
        {
            Directory.CreateDirectory(target);
            progress?.Report(0);
            for (int i=0;i<copies.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var copy = copies[i];
                CopyVerified(copy);
                progress?.Report((i+1d)/(copies.Count+1));
            }
            token.ThrowIfCancellationRequested();
            NoteDisk.SaveIndex(target,NoteDisk.MergeIndex(merged.Values,existing,incoming));
            save();
            foreach (var copy in copies)
                if (retired.Contains(copy.Source)) RecycleMemo(copy.Source);
                else File.Delete(copy.Source);
            if (File.Exists(sourceIndex)) File.Delete(sourceIndex);
            StorageRecovery.Complete(data);
        }
        catch
        {
            StorageRecovery.Recover(data);
            if (create && Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any()) Directory.Delete(target);
            throw;
        }
    }

    void CopyVerified(StorageMoveFile file)
    {
        Copy(file.Source,file.Target);
        using var source=File.OpenRead(file.Source);
        using var destination=File.OpenRead(file.Target);
        if (source.Length!=destination.Length || !SHA256.HashData(source).SequenceEqual(SHA256.HashData(destination)))
            throw new IOException();
    }
}
