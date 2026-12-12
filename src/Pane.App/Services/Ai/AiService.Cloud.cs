using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Pane.Contracts;
using Pane.Localization;
using Pane.Services.Cloud;
using Pane.Settings;

namespace Pane.Services.Ai;

public sealed partial class AiService
{
    volatile AiCloudService? cloud;

    internal void SetCloud(AiCloudService? value)
    {
        if (cloud != null) cloud.Changed -= CloudChanged;
        cloud = value;
        if (value != null) value.Changed += CloudChanged;
        CloudChanged(this, EventArgs.Empty);
    }

    void CloudChanged(object? sender, EventArgs args)
    {
        if (store.Current.Ai.UseCloud) Notify();
    }

    public AiCloudProblem? CloudProblem => !moduleEnabled || !store.Current.Ai.UseCloud ? null :
        cloud is not {} service ? AiCloudProblem.CloudOff :
        service.CurrentSession == null ? AiCloudProblem.SignInRequired : null;

    static AiCloudModel? CloudModel(IReadOnlyList<AiCloudModel>? catalog, AiSettings settings, string? requested) =>
        catalog?.FirstOrDefault(m => m.Id == requested) ?? catalog?.FirstOrDefault(m => m.Id == settings.CloudModel) ?? catalog?.FirstOrDefault();

    AiCloudService RequireCloud() => cloud ?? throw new AiCloudException(AiCloudProblem.CloudOff);

    static async Task<IReadOnlyList<AiCloudModel>> Catalog(AiCloudService service, CancellationToken ct)
    {
        if (service.CurrentSession == null) throw new AiCloudException(AiCloudProblem.SignInRequired);
        if (service.Models is {} cached) return cached;
        var result = await service.RefreshAsync(ct);
        if (result.Error == "unauthorized") throw new AiCloudException(AiCloudProblem.SignInRequired);
        if (!result.Ok) throw new AiNetworkException(Strings.Ai_NetworkFailed);
        return service.Models ?? [];
    }

    static string? GatewayError(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error)) return null;
        return error.ValueKind == JsonValueKind.String ? error.GetString() : AiProtocol.String(error, "code") ?? AiProtocol.String(error, "type");
    }

    static async IAsyncEnumerable<string> CloudStream(AiCloudService service, AiCloudService.Session owner,
        AiSettings settings, IReadOnlyList<AiChatMessage> messages, string? requested, CancellationTokenSource first,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var catalog = await Catalog(service, ct);
        var model = CloudModel(catalog, settings, requested) ?? throw new AiCredentialException(Strings.Ai_NoModels);
        var images = await AiImage.Prepare(messages, ct);
        var effort = model.Capabilities.HasFlag(AiCapability.Thinking) ? settings.Reasoning : AiReasoningEffort.Default;
        var body = AiProtocol.Body(model.Id, messages, false, effort, images);
        using var response = await service.ChatAsync(owner, body, ct);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await service.ExpireAsync(owner);
                throw new AiCloudException(AiCloudProblem.SignInRequired);
            }
            var error = await Json(response, ct);
            string? code = GatewayError(error);
            if ((int)response.StatusCode == 402)
            {
                service.RefreshAfterRequest(owner);
                if (code == "insufficient_points") throw new AiCloudException(AiCloudProblem.InsufficientPoints);
            }
            if (response.StatusCode == HttpStatusCode.Forbidden && code == "model_not_allowed")
                throw new AiCloudException(AiCloudProblem.ModelNotAllowed);
            throw AiProtocol.Error((int)response.StatusCode, error, false);
        }
        await foreach (var part in ReadStream(response, false, false, first, ct)) yield return part;
        service.RefreshAfterRequest(owner);
    }
}
