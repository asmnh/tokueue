using System.Net.Http.Json;
using System.Text.Json;
using Tokueue.InferenceClient;

namespace Tokueue.LlamaCppInference;

public sealed record ModelDownloadOptions(bool Enabled);

public sealed partial class LlamaCppMachineClient(
    HttpClient client, TimeProvider? timeProvider = null, ModelDownloadOptions? downloads = null) : IGuardedMachineClient
{
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<MachineObservation> ObserveAsync(Uri baseUrl, CancellationToken cancellationToken)
    {
        var catalog = await ReadCatalogAsync(baseUrl, routerOnly: false, cancellationToken);
        var observation = catalog.Observation;
        if (observation.Availability != MachineAvailability.Ready)
        {
            return observation;
        }

        var models = new List<MachineModel>(observation.Models.Count);
        foreach (var model in observation.Models)
        {
            models.Add(model.Residency switch
            {
                MachineResidency.Loaded =>
                    await ObserveSlotsAsync(baseUrl, observation.Mode, model, catalog.Properties, cancellationToken),
                MachineResidency.Sleeping when observation.Mode == MachineMode.Router =>
                    await ObserveSleepingAsync(baseUrl, model, cancellationToken),
                _ => model
            });
        }
        return observation with { Models = models.AsReadOnly() };
    }

    public Task<MachineOperationResult> LoadModelAsync(Uri baseUrl, string model, CancellationToken cancellationToken) =>
        LoadModelAsync(baseUrl, model, _ => true, cancellationToken);

    public async Task<MachineOperationResult> LoadModelAsync(Uri baseUrl, string model,
        Func<MachineObservation, bool> allow, CancellationToken cancellationToken)
    {
        var catalog = await ReadCatalogAsync(baseUrl, routerOnly: true, cancellationToken);
        var (result, target) = FindManagementTarget(catalog.Observation, model);
        if (target is null)
        {
            return result;
        }
        if (!allow(catalog.Observation))
        {
            return MachineOperationResult.PreconditionFailed;
        }
        if (target.Residency is MachineResidency.Loaded or MachineResidency.Loading or MachineResidency.Sleeping)
        {
            return MachineOperationResult.Accepted;
        }

        if (target.Residency is not (MachineResidency.Registered or MachineResidency.Failed))
        {
            return MachineOperationResult.Rejected;
        }
        if (!target.ColdStartAllowed)
        {
            return MachineOperationResult.DownloadPolicyDenied;
        }

        var limit = catalog.Observation.MaxResidentModels;
        if (catalog.Observation.UsesAutomaticMemoryEviction || limit is null ||
            (limit > 0 && catalog.Observation.Models.Count(CouldOccupyAnInstance) >= limit))
        {
            return MachineOperationResult.Rejected;
        }

        return await ControlAsync(baseUrl, "/models/load", target.Id, cancellationToken, catalog.Observation.CompleteInventory ? target.Profile?.Revision : null);
    }

    public Task<MachineOperationResult> UnloadModelAsync(Uri baseUrl, string model, CancellationToken cancellationToken) =>
        UnloadModelAsync(baseUrl, model, _ => true, cancellationToken);

    public async Task<MachineOperationResult> UnloadModelAsync(Uri baseUrl, string model,
        Func<MachineObservation, bool> allow, CancellationToken cancellationToken)
    {
        var catalog = await ReadCatalogAsync(baseUrl, routerOnly: true, cancellationToken);
        var (result, target) = FindManagementTarget(catalog.Observation, model);
        if (target is null)
        {
            return result;
        }
        if (target.Residency is MachineResidency.Registered or MachineResidency.Failed)
        {
            return MachineOperationResult.Accepted;
        }
        if (target.Residency is not (MachineResidency.Loaded or MachineResidency.Sleeping))
        {
            return MachineOperationResult.Rejected;
        }

        if (target.Pinned || !allow(catalog.Observation))
        {
            return MachineOperationResult.PreconditionFailed;
        }
        var revision = catalog.Observation.CompleteInventory ? target.Profile?.Revision : null;
        var query = ChildQuery(target.Id);
        var props = (await GetAsync(baseUrl, "/props", query, cancellationToken)).Body;
        var sleeping = Property(props, "is_sleeping").ValueKind;
        if (target.Residency == MachineResidency.Sleeping)
        {
            return sleeping == JsonValueKind.True
                ? await ControlAsync(baseUrl, "/models/unload", target.Id, cancellationToken, revision)
                : MachineOperationResult.Rejected;
        }

        var total = TotalSlotsFrom(props);
        if (sleeping != JsonValueKind.False || total is null ||
            Property(props, "endpoint_slots").ValueKind == JsonValueKind.False)
        {
            return MachineOperationResult.Rejected;
        }

        var slots = await ReadSlotsAsync(baseUrl, query, cancellationToken);
        return slots.Total == total && slots.Busy == 0
            ? await ControlAsync(baseUrl, "/models/unload", target.Id, cancellationToken, revision)
            : MachineOperationResult.Rejected;
    }

    private async Task<Catalog> ReadCatalogAsync(Uri baseUrl, bool routerOnly, CancellationToken cancellationToken)
    {
        var observedAt = clock.GetUtcNow();
        var props = await GetAsync(baseUrl, "/props", null, cancellationToken);
        var role = Property(props.Body, "role");
        var fixedModel = ReadString(Property(props.Body, "model_alias"));
        var mode = ReadString(role) switch
        {
            "router" => MachineMode.Router,
            "instance" when fixedModel is not null => MachineMode.Fixed,
            _ when role.ValueKind == JsonValueKind.Undefined && fixedModel is not null => MachineMode.Fixed,
            _ => MachineMode.Unknown
        };
        if (!props.IsSuccess || mode == MachineMode.Unknown)
        {
            return new(new(observedAt, MachineMode.Unknown, ProbeAvailability(props), null, []), default);
        }

        var limit = mode == MachineMode.Fixed ? 1 : NonnegativeInt(Property(props.Body, "max_instances"));
        if (routerOnly && mode == MachineMode.Fixed)
        {
            return new(new(observedAt, mode, MachineAvailability.Ready, limit, []), props.Body);
        }

        var inventory = await GetAsync(baseUrl, "/models", null, cancellationToken);
        var models = ReadModels(inventory.Body, mode, fixedModel, props.Body, downloads?.Enabled == true);
        if (!inventory.IsSuccess || models is null)
        {
            return new(new(observedAt, mode, ProbeAvailability(inventory), limit, []), props.Body);
        }

        var automaticMemoryEviction = Property(inventory.Body, "data").EnumerateArray().Any(item =>
            Property(item, "memory").ValueKind != JsonValueKind.Undefined);
        return new(new(observedAt, mode, MachineAvailability.Ready, limit, models)
        {
            CompleteInventory = mode == MachineMode.Router && limit.HasValue && !automaticMemoryEviction &&
                Property(props.Body, "models_autoload").ValueKind == JsonValueKind.False &&
                Property(Property(inventory.Body, "tokueue"), "revision_guard").ValueKind == JsonValueKind.True &&
                Property(Property(inventory.Body, "tokueue"), "complete").ValueKind == JsonValueKind.True &&
                NonnegativeInt(Property(Property(inventory.Body, "tokueue"), "count")) == models.Count &&
                models.All(model => model.Residency != MachineResidency.Unknown),
            Memory = ReadMemory(Property(inventory.Body, "tokueue")),
            UsesAutomaticMemoryEviction = automaticMemoryEviction
        }, props.Body);
    }

    private static IReadOnlyList<MachineModel>? ReadModels(
        JsonElement body, MachineMode mode, string? fixedModel, JsonElement props, bool allowDownloads)
    {
        var data = Property(body, "data");
        if (data.ValueKind != JsonValueKind.Array ||
            (mode == MachineMode.Fixed && data.GetArrayLength() != 1))
        {
            return null;
        }

        var models = new List<MachineModel>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in data.EnumerateArray())
        {
            var id = ReadString(Property(item, "id"));
            if (id is null || !names.Add(id) || (mode == MachineMode.Fixed && id != fixedModel))
            {
                return null;
            }

            var aliases = new List<string>();
            var aliasList = Property(item, "aliases");
            if (aliasList.ValueKind == JsonValueKind.Array)
            {
                foreach (var aliasValue in aliasList.EnumerateArray())
                {
                    var alias = ReadString(aliasValue);
                    if (alias == id)
                    {
                        continue;
                    }
                    if (alias is null || !names.Add(alias))
                    {
                        return null;
                    }
                    aliases.Add(alias);
                }
            }
            else if (aliasList.ValueKind != JsonValueKind.Undefined)
            {
                return null;
            }

            var model = new MachineModel(id, aliases.AsReadOnly(), MachineResidency.Unknown,
                ContextTokens: PositiveInt(Property(item, "context_length")))
            {
                MaxInputTokens = PositiveInt(Property(item, "max_input_tokens")),
                MaxOutputTokens = PositiveInt(Property(item, "max_output_tokens"))
            };
            if (mode == MachineMode.Fixed)
            {
                var residency = Property(props, "is_sleeping").ValueKind switch
                {
                    JsonValueKind.True => MachineResidency.Sleeping,
                    JsonValueKind.False => MachineResidency.Loaded,
                    _ => MachineResidency.Unknown
                };
                models.Add(model with
                {
                    Residency = residency, TotalSlots = TotalSlotsFrom(props),
                    ContextTokens = Minimum(model.ContextTokens, ContextFrom(props))
                });
            }
            else
            {
                var status = Property(item, "status");
                var residency = RouterResidency(status);
                var coldStartAllowed = residency is MachineResidency.Registered or MachineResidency.Failed &&
                    (allowDownloads || UsesOfflineWorker(status, id));
                models.Add(Describe(item, status, model with { Residency = residency, ColdStartAllowed = coldStartAllowed }));
            }
        }

        return models.AsReadOnly();
    }

    private static bool UsesOfflineWorker(JsonElement status, string id)
    {
        // The effective preset distinguishes --offline from another argument whose value happens to be "--offline".
        var args = Property(status, "args");
        var preset = ReadString(Property(status, "preset"));
        if (preset is null || args.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var offlineArg = false;
        foreach (var argument in args.EnumerateArray())
        {
            var value = ReadString(argument);
            // The Docker Hub resolver can contact the network before the offline download check.
            if (argument.ValueKind != JsonValueKind.String || value is "--docker-repo" or "-dr")
            {
                return false;
            }
            offlineArg |= value == "--offline";
        }
        // llama.cpp's preset renderer uses LF and escapes newlines inside option values.
        var lines = preset.Split('\n');
        if (!offlineArg || lines[0] != $"[{id}]")
        {
            return false;
        }

        string? offline = null;
        var continuation = false;
        foreach (var line in lines.AsSpan(1))
        {
            var continuedValue = continuation;
            continuation = line.EndsWith('\\');
            if (continuedValue)
            {
                continue;
            }

            var parts = line.Split(" = ", 2, StringSplitOptions.None);
            if (parts.Length != 2)
            {
                continue;
            }
            switch (parts[0])
            {
                case "offline" when offline is null:
                    offline = parts[1];
                    break;
                case "offline":
                case "docker-repo":
                    return false;
            }
        }

        return offline is "1" or "true" or "on" or "enabled";
    }

    private async Task<MachineModel> ObserveSlotsAsync(
        Uri baseUrl, MachineMode mode, MachineModel model, JsonElement props, CancellationToken cancellationToken)
    {
        var query = mode == MachineMode.Router ? ChildQuery(model.Id) : null;
        if (mode == MachineMode.Fixed && Property(props, "endpoint_slots").ValueKind == JsonValueKind.False)
        {
            return model;
        }

        var slots = await ReadSlotsAsync(baseUrl, query, cancellationToken);
        var reportedTotal = model.TotalSlots;
        var reportedContext = model.ContextTokens;
        if (mode == MachineMode.Router && !slots.CompleteContext)
        {
            var childProps = (await GetAsync(baseUrl, "/props", query, cancellationToken)).Body;
            reportedTotal = TotalSlotsFrom(childProps);
            reportedContext = Minimum(reportedContext, ContextFrom(childProps));
        }

        return model with
        {
            TotalSlots = reportedTotal ?? slots.Total,
            BusySlots = reportedTotal is null || reportedTotal == slots.Total ? slots.Busy : null,
            ContextTokens = slots.CompleteContext || reportedContext.HasValue ? Minimum(slots.Context, reportedContext) : null
        };
    }

    private async Task<MachineModel> ObserveSleepingAsync(Uri baseUrl, MachineModel model, CancellationToken cancellationToken)
    {
        var props = (await GetAsync(baseUrl, "/props", ChildQuery(model.Id), cancellationToken)).Body;
        return Property(props, "is_sleeping").ValueKind == JsonValueKind.True
            ? model with { TotalSlots = TotalSlotsFrom(props), ContextTokens = Minimum(model.ContextTokens, ContextFrom(props)) }
            : model;
    }

    private async Task<SlotObservation> ReadSlotsAsync(Uri baseUrl, string? query, CancellationToken cancellationToken)
    {
        var slots = (await GetAsync(baseUrl, "/slots", query, cancellationToken)).Body;
        if (slots.ValueKind != JsonValueKind.Array || slots.GetArrayLength() == 0)
        {
            return default;
        }

        var count = slots.GetArrayLength();
        var ids = new HashSet<int>();
        int? busy = 0;
        int? context = null;
        var complete = true;
        foreach (var slot in slots.EnumerateArray())
        {
            if (NonnegativeInt(Property(slot, "id")) is not int id || id >= count || !ids.Add(id))
            {
                return default;
            }
            busy = Property(slot, "is_processing").ValueKind switch
            {
                JsonValueKind.True => busy + 1,
                JsonValueKind.False => busy,
                _ => null
            };
            var tokens = PositiveInt(Property(slot, "n_ctx"));
            complete &= tokens.HasValue;
            context = Minimum(context, tokens);
        }
        return new SlotObservation(count, busy, context, complete);
    }

    private static (MachineOperationResult Result, MachineModel? Model) FindManagementTarget(
        MachineObservation observation, string model) =>
        (observation.Availability, observation.Mode) switch
        {
            (MachineAvailability.Unavailable, _) => (MachineOperationResult.Unavailable, null),
            (MachineAvailability.Ready, MachineMode.Router) => (MachineOperationResult.Rejected,
                observation.Models.FirstOrDefault(entry => entry.Id == model ||
                    entry.Aliases.Contains(model, StringComparer.Ordinal))),
            _ => (MachineOperationResult.Unsupported, null)
        };

    private async Task<MachineOperationResult> ControlAsync(
        Uri baseUrl, string route, string model, CancellationToken cancellationToken, string? revision)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint(baseUrl, route, null))
        {
            Content = JsonContent.Create(new { model })
        };
        if (revision != null) request.Headers.Add("X-Tokueue-Revision", revision);
        var response = await SendAsync(request, cancellationToken);
        return response.Status switch
        {
            412 when revision != null => MachineOperationResult.PreconditionFailed,
            405 or 501 => MachineOperationResult.Unsupported,
            0 or 429 or >= 500 => MachineOperationResult.Unavailable,
            _ when response.IsSuccess && Property(response.Body, "success").ValueKind == JsonValueKind.True =>
                MachineOperationResult.Accepted,
            _ => MachineOperationResult.Rejected
        };
    }

    private async Task<HttpResult> GetAsync(Uri baseUrl, string route, string? query, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint(baseUrl, route, query));
        return await SendAsync(request, cancellationToken);
    }

    private async Task<HttpResult> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var status = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                return new HttpResult(status, default);
            }

            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            try
            {
                using var document = JsonDocument.Parse(body, JsonOptions);
                return new HttpResult(status, document.RootElement.Clone());
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException)
            {
                return new HttpResult(status, default);
            }
        }
        catch (HttpRequestException)
        {
            return default;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return default;
        }
    }

    private static MachineAvailability ProbeAvailability(HttpResult result) =>
        result.Status is >= 200 and < 300 or 404 or 405 or 501
            ? MachineAvailability.Unsupported
            : MachineAvailability.Unavailable;

    private static MachineResidency RouterResidency(JsonElement status) =>
        ReadString(Property(status, "value")) switch
        {
            "unloaded" when Property(status, "failed").ValueKind == JsonValueKind.True => MachineResidency.Failed,
            "unloaded" => MachineResidency.Registered,
            "loading" => MachineResidency.Loading,
            "loaded" => MachineResidency.Loaded,
            "sleeping" => MachineResidency.Sleeping,
            "downloading" => MachineResidency.Downloading,
            "incomplete" => MachineResidency.Incomplete,
            "downloaded" => MachineResidency.Downloaded,
            _ => MachineResidency.Unknown
        };

    private static bool CouldOccupyAnInstance(MachineModel model) =>
        model.Residency is MachineResidency.Loaded or MachineResidency.Loading or MachineResidency.Sleeping or MachineResidency.Unknown;

    private static string ChildQuery(string id) => $"model={Uri.EscapeDataString(id)}&autoload=0";

    // The configured base URL supplies the path prefix. Management owns the query because
    // even reload=0 on the upstream inventory endpoint can unload running models.
    private static Uri Endpoint(Uri baseUrl, string route, string? query) => new UriBuilder(baseUrl)
    {
        Path = baseUrl.AbsolutePath.TrimEnd('/') + route,
        Query = query ?? string.Empty
    }.Uri;

    private static int? TotalSlotsFrom(JsonElement props) => PositiveInt(Property(props, "total_slots"));

    private static int? Minimum(int? left, int? right) =>
        left is int a && right is int b ? Math.Min(a, b) : left ?? right;

    private static int? ContextFrom(JsonElement props) =>
        PositiveInt(Property(Property(props, "default_generation_settings"), "n_ctx"));

    private static JsonElement Property(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? value : default;

    private static int? PositiveInt(JsonElement value) => NonnegativeInt(value) is int number && number > 0 ? number : null;

    private static int? NonnegativeInt(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0 ? number : null;

    private static string? ReadString(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        try
        {
            return value.GetString() is { Length: > 0 } text && !text.Contains('\0') ? text : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private sealed record Catalog(MachineObservation Observation, JsonElement Properties);

    private readonly record struct SlotObservation(int? Total, int? Busy, int? Context, bool CompleteContext);

    private readonly record struct HttpResult(int Status, JsonElement Body)
    {
        public bool IsSuccess => Status is >= 200 and < 300;
    }
}
