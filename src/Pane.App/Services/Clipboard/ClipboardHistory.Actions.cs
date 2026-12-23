using System.Globalization;
using System.Text;
using Pane.Contracts;
using Pane.Localization;

namespace Pane.Services.Clipboard;

internal sealed partial class ClipboardHistory
{
    readonly List<ClipTag> tags=[];
    static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    public IReadOnlyList<ClipTag> Tags(){lock(sync)return tags.ToArray();}
    public void SetTags(string id,IReadOnlyList<string> names)
    {
        lock(sync){
            int i=entries.FindIndex(c=>c.Entry.Id==id);if(i<0)return;
            var selected=new List<string>();
            foreach(var name in names.Select(n=>n.Trim()).Where(n=>n.Length>0).Distinct(Names)){
                var tag=tags.Find(t=>Names.Equals(t.Name,name));
                if(tag==null){tag=new(name,null);tags.Add(tag);}
                TrackTag(tag);
                selected.Add(tag.Name);
            }
            var clip=entries[i];entries[i]=clip with{Replica=clip.Replica?.TaggedNow(),Entry=clip.Entry with{Tags=selected.ToArray()}};
            Schedule();
        }
        NotifyChanged();
    }
    static ClipTag TagDefinition(string name,int? color)
    {
        if(string.IsNullOrWhiteSpace(name)||color is <1 or >6)throw new ArgumentException(Strings.Settings_Clipboard_TagInvalid);
        return new(name.Trim(),color);
    }
    public ClipTag CreateTag(string name,int? color)
    {
        var tag=TagDefinition(name,color);
        lock(sync){
            if(tags.Exists(t=>Names.Equals(t.Name,tag.Name)))
                throw new ArgumentException(Strings.Settings_Clipboard_TagRenameFailed);
            tags.Add(tag);
            TrackTag(tag);
            Schedule();
        }
        NotifyChanged();
        return tag;
    }
    public void UpdateTag(string name,string newName,int? color)=>ModifyTag(name,TagDefinition(newName,color));
    public void DeleteTag(string name)=>ModifyTag(name,null);
    void ModifyTag(string name,ClipTag? replacement)
    {
        lock(sync){
            int index=tags.FindIndex(t=>Names.Equals(t.Name,name));if(index<0)return;
            if(replacement==null)tags.RemoveAt(index);
            else{
                int other=tags.FindIndex(t=>Names.Equals(t.Name,replacement.Name));
                if(other>=0&&other!=index)
                    throw new ArgumentException(Strings.Settings_Clipboard_TagRenameFailed);
                tags[index]=replacement;
            }
            TrackTagChange(name,replacement);
            for(int i=0;i<entries.Count;i++){
                var clip=entries[i];if(!clip.Entry.Tags.Contains(name,Names))continue;
                var names=clip.Entry.Tags.Select(n=>Names.Equals(n,name)?replacement?.Name:n).OfType<string>().ToArray();
                entries[i]=clip with{Replica=clip.Replica?.TaggedNow(),Entry=clip.Entry with{Tags=names}};
            }
            Schedule();
        }
        NotifyChanged();
    }
    public void UpdateText(string id,string text)
    {
        lock(sync){
            int i=entries.FindIndex(c=>c.Entry.Id==id);if(i<0)return;
            var clip=entries[i];
            if(clip.Entry.Kind is ClipKind.Files or ClipKind.Image)throw new NotSupportedException();
            if(string.IsNullOrEmpty(text))return;
            string hash=Hash(Encoding.UTF8.GetBytes(text));
            var nextKind=ClipboardClassifier.Classify(text);
            var prevSens=clip.EffectiveSensitivity;
            ClipSensitivity? nextSens=prevSens?.Manual switch
            {
                false => new ClipSensitivity(false, "", "", [], [], false, SensitiveDetector.CurrentVersion),
                true => SensitiveDetector.Evaluate(nextKind, text, clip.Markers, true, settings.Current.Agent.EntropyDetection),
                _ => null
            };
            entries[i]=new(clip.Entry with{Text=text,Kind=nextKind,Rich=false,Sensitivity=nextSens},"t:"+hash,null,clip.Replica?.Edited(),hash){Markers=clip.Markers};
            if(nextSens==null)EnqueuePendingSensitive(id);
            Schedule();
        }
        NotifyChanged();
    }
    internal static int ColorRgb(string text)
    {
        string value=text.Trim();int rgb;
        if(value.StartsWith('#')){
            string hex=value[1..];
            if(hex.Length==3)hex=string.Concat(hex.Select(c=>new string(c,2)));
            rgb=int.Parse(hex[^6..],NumberStyles.HexNumber,CultureInfo.InvariantCulture);
        }else{
            var parts=value[(value.IndexOf('(')+1)..^1].Split(',');
            rgb=(int.Parse(parts[0])<<16)|(int.Parse(parts[1])<<8)|int.Parse(parts[2]);
        }
        return rgb;
    }
    // 读盘、复制图片都在后台，拖放的界面线程只等结果
    public Task<ClipDragContent> DragContentAsync(string id,CancellationToken cancellationToken)=>Task.Run(async()=>
    {
        var (entry,formats)=(await Resolve(id,false,null,false,cancellationToken).ConfigureAwait(false))!.Value;
        if(entry.Kind==ClipKind.Image)
            return new ClipDragContent(null,null,null,[ClipboardImageFile.CopyForPaste(entry.ContentPath!,entry.CopiedAt)]);
        if(entry.Kind!=ClipKind.Files)return new ClipDragContent(entry.Text,formats?.Html,formats?.Rtf,[]);
        string[] files=[..(entry.Files??[]).Where(p=>File.Exists(p)||Directory.Exists(p))];
        return files.Length>0?new ClipDragContent(null,null,null,files):throw new FileNotFoundException(Strings.Files_CopyMissing);
    },cancellationToken);
    static ClipEntry PasteRepresentation(ClipEntry entry,ClipPasteAs kind)
    {
        string text;
        switch(kind){
            case ClipPasteAs.Paths or ClipPasteAs.FileNames when entry.Kind==ClipKind.Files:
                var files=entry.Files??[];
                foreach(string path in files)if(!File.Exists(path)&&!Directory.Exists(path))throw new FileNotFoundException(Strings.Common_FileNotFound,path);
                text=string.Join("\r\n",kind==ClipPasteAs.Paths?files:files.Select(Path.GetFileName));break;
            case ClipPasteAs.ImageFile when entry.Kind==ClipKind.Image:
                if(!File.Exists(entry.ContentPath))throw new FileNotFoundException(Strings.Clipboard_ImageMissing);
                string imageFile=ClipboardImageFile.CopyForPaste(entry.ContentPath,entry.CopiedAt);
                return entry with{Kind=ClipKind.Files,Files=[imageFile],Text=null};
            case ClipPasteAs.Hex or ClipPasteAs.Rgb when entry.Kind==ClipKind.Color:
                int rgb=ColorRgb(entry.Text!);
                text=kind==ClipPasteAs.Hex?$"#{rgb:X6}":FormattableString.Invariant($"rgb({rgb>>16}, {(rgb>>8)&255}, {rgb&255})");break;
            default:throw new NotSupportedException();
        }
        return entry with{Kind=ClipKind.Text,Text=text,Files=null,Rich=false};
    }
}
