using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Pane.Contracts;

namespace Pane.Settings;

// 内层契约只负责原生的源生成读写，不再次调用缺省值转换器。
[JsonSerializable(typeof(LauncherSettings))]
[JsonSerializable(typeof(AiSettings))]
[JsonSerializable(typeof(IconSettings))]
[JsonSerializable(typeof(RenameRule))]
[JsonSerializable(typeof(SuperPanelSettings))]
[JsonSourceGenerationOptions(UseStringEnumConverter = true)]
internal partial class SettingsRecordJson : JsonSerializerContext { }

internal abstract class SettingsDefaultsConverter<T>(JsonTypeInfo<T> contract, T defaults) : JsonConverter<T>
    where T : class
{
    readonly JsonObject defaultFields = JsonSerializer.SerializeToNode(defaults, contract)!.AsObject();

    public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (JsonNode.Parse(ref reader) is not JsonObject fields) throw new JsonException();
        foreach (var (name, value) in defaultFields)
            if (!fields.ContainsKey(name)) fields.Add(name, value?.DeepClone());
        return fields.Deserialize(contract)!;
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, contract);
}

internal sealed class LauncherDefaultsConverter() : SettingsDefaultsConverter<LauncherSettings>(
    SettingsRecordJson.Default.LauncherSettings, new LauncherSettings(null!));

internal sealed class AiDefaultsConverter() : SettingsDefaultsConverter<AiSettings>(
    SettingsRecordJson.Default.AiSettings, new AiSettings());

internal sealed class IconDefaultsConverter() : SettingsDefaultsConverter<IconSettings>(
    SettingsRecordJson.Default.IconSettings, new IconSettings());

internal sealed class RenameRuleDefaultsConverter() : SettingsDefaultsConverter<RenameRule>(
    SettingsRecordJson.Default.RenameRule, new RenameRule(default));

internal sealed class SuperPanelConverter : JsonConverter<SuperPanelSettings>
{
    public override SuperPanelSettings Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var schema = SettingsRecordJson.Default;
        var original = reader;
        try { return JsonSerializer.Deserialize(ref reader, schema.SuperPanelSettings)!; }
        catch (JsonException)
        {
            // 新字段中个别值类型不兼容时，保留同一列表的其他条目和原来的设置。
            reader = original;
            if (JsonNode.Parse(ref reader) is not JsonObject fields) throw;
            void Repair<T>(string name, JsonTypeInfo<T> itemType)
            {
                if (fields[name] is not JsonArray items) { fields.Remove(name); return; }
                for (int i = items.Count - 1; i >= 0; i--)
                    try { items[i].Deserialize(itemType); }
                    catch (JsonException) { items.RemoveAt(i); }
            }
            Repair(nameof(SuperPanelSettings.Actions), schema.String);
            Repair(nameof(SuperPanelSettings.FileActions), schema.String);
            Repair(nameof(SuperPanelSettings.HomeTools), schema.String);
            Repair(nameof(SuperPanelSettings.CustomActions), schema.SuperCustomAction);
            Repair(nameof(SuperPanelSettings.ProgramRules), schema.SuperProgramRule);
            return fields.Deserialize(schema.SuperPanelSettings)!;
        }
    }

    public override void Write(Utf8JsonWriter writer, SuperPanelSettings value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, SettingsRecordJson.Default.SuperPanelSettings);
}
