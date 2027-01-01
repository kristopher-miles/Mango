using Mango.Providers;

namespace Mango.Peers;

internal sealed record RatedCapability(string Name, string Kind, int Rating, Revision Revision);

internal sealed record HistoricalModel(Guid Owner, string Name, string? Alias, Dictionary<string, int?> Ratings,
    Dictionary<string, int?>? AliasRatings)
{
    internal static HistoricalModel? From(SharedModel model, ModelRatings ratings)
    {
        // Before ExactName, the compatibility alias carried the native identifier.
        var name = Readable(model.ExactName) ?? (model.AliasExplicit == false ? Readable(model.Alias) : null);
        if (name is null) return null;
        var alias = Readable(model.UserAlias);
        return new(model.Owner, name, alias, ratings.Exact(name)?.Ratings ?? model.Ratings, ratings.Alias(alias)?.AliasRatings);

        string? Readable(string? text)
        {
            if (text is null || !ProviderIdentity.PublicIdentifier(text) || ProviderIdentity.IsInstanceUuid(text) ||
                text.Equals(model.Deployment, StringComparison.OrdinalIgnoreCase) ||
                text.Length >= 32 && text.All(char.IsAsciiHexDigit) ||
                text.StartsWith("model-", StringComparison.OrdinalIgnoreCase) && text.Length == 18 && text[6..].All(char.IsAsciiHexDigit))
                return null;
            return text;
        }
    }
}

internal sealed class ModelRatings
{
    private readonly Dictionary<(Guid Owner, string Deployment), string> observedNames;
    private readonly Dictionary<string, SharedModel> exact;
    private readonly Dictionary<string, SharedModel> aliases;

    public ModelRatings(PeerSnapshot snapshot, Dictionary<string, Deployment> local)
    {
        observedNames = snapshot.Records.Catalogs.SelectMany(catalog => catalog.Models.Select(model =>
                (Key: (catalog.Node, model.Id), Name: model.ProviderIdentifiers?.FirstOrDefault() ?? model.DisplayName)))
            .ToDictionary(item => item.Key, item => item.Name);
        if (snapshot.Self is { } self)
            foreach (var item in local.Values)
                observedNames[(self.Id, item.Id)] = ExactName(item);
        var shared = snapshot.Records.Models.Where(item => !item.Removed).ToArray();
        exact = shared.Where(item => item.RatingsRevision.HasValue || item.Ratings.Count != 0)
            .Select(item => (Name: Name(item), Model: item)).Where(item => item.Name is not null)
            .OrderByDescending(item => ExactRevision(item.Model)).ThenBy(item => item.Model.Id, StringComparer.Ordinal)
            .DistinctBy(item => item.Name!, StringComparer.Ordinal).ToDictionary(item => item.Name!, item => item.Model, StringComparer.Ordinal);
        aliases = shared.Where(item => item.RatedAlias is not null && item.AliasRatings is not null && item.AliasRatingRevision.HasValue)
            .OrderByDescending(item => item.AliasRatingRevision).ThenBy(item => item.Id, StringComparer.Ordinal)
            .DistinctBy(item => item.RatedAlias!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(item => item.RatedAlias!, StringComparer.OrdinalIgnoreCase);
    }

    public static string ExactName(Deployment model) => model.ProviderIdentifiers.FirstOrDefault() ?? model.Model.DisplayName;
    public string? Name(SharedModel model) => model.ExactName ?? observedNames.GetValueOrDefault((model.Owner, model.Deployment));
    public SharedModel? Exact(string? name) => name is null ? null : exact.GetValueOrDefault(name);
    public SharedModel? Alias(string? name) => name is null ? null : aliases.GetValueOrDefault(name);
    public static Revision ExactRevision(SharedModel model) => model.RatingsRevision ?? model.Revision;

    public int? FirstClassRating(Deployment model) => new[] { "text", "image" }.Where(modality => Supports(model, modality))
        .SelectMany(modality => Capabilities(model, modality)).Select(row => (int?)row.Rating).Max();

    public int? HighestRating(Deployment model) => (Exact(ExactName(model))?.Ratings ?? model.Options.Ratings).Values
        .Concat(Alias(model.Alias)?.AliasRatings?.Values.AsEnumerable() ?? []).Max();

    public IEnumerable<RatedCapability> Capabilities(Deployment model, string modality)
    {
        if (!Supports(model, modality))
            yield break;
        var name = ExactName(model);
        var record = Exact(name);
        if (ProviderIdentity.PublicIdentifier(name) && Rating(record?.Ratings ?? model.Options.Ratings, modality) is { } exactRating)
            yield return new(name, "model", exactRating, record is null ? default : ExactRevision(record));
        if (model.Alias is { } alias && Alias(alias) is { AliasRatings: { } ratings, AliasRatingRevision: { } revision } &&
            Rating(ratings, modality) is { } aliasRating)
            yield return new(alias, "alias", aliasRating, revision);
    }

    public static string Modality(string? input) => input?.Trim().ToLowerInvariant() switch
    {
        "text" or "chat" => "text", "image" or "images" => "image", "audio" => "audio",
        "embeddings" => "embeddings", "systemone" => "systemOne",
        _ => throw new PeerFailure(400, "Specify text, image, audio, embeddings, or systemOne as the modality.")
    };

    public static bool Allows(InferenceAccess access, string modality) => modality switch
    {
        "text" => access.Allows(InferenceScope.Chat), "image" => access.Allows(InferenceScope.Images),
        "audio" => access.Allows(InferenceScope.Transcription) || access.Allows(InferenceScope.Speech),
        "embeddings" => access.Allows(InferenceScope.Embeddings), _ => access.Allows(InferenceScope.SystemOne)
    };

    private static bool Supports(Deployment model, string modality) => model.Model.Operations.Any(operation => modality switch
    {
        "text" => operation == InferenceOperation.Chat, "image" => operation == InferenceOperation.Images,
        "audio" => operation is InferenceOperation.Speech or InferenceOperation.Transcription,
        "embeddings" => operation == InferenceOperation.Embeddings, _ => operation == InferenceOperation.SystemOne
    });

    private static string? RatingModality(string label) => label.Trim().ToLowerInvariant() switch
    {
        "text" or "chat" => "text", "image" or "images" => "image",
        "audio" or "speech" or "transcription" => "audio", "embedding" or "embeddings" => "embeddings",
        "systemone" => "systemOne", _ => null
    };

    private static int? Rating(Dictionary<string, int?> ratings, string modality)
    {
        var direct = ratings.Where(pair => RatingModality(pair.Key) == modality).ToArray();
        return direct.Length > 0 ? direct.Max(pair => pair.Value) :
            ratings.Where(pair => RatingModality(pair.Key) is null).Select(pair => pair.Value).Max();
    }
}

internal sealed partial class PeerNetwork
{
    public RatedCapability[] ReadNodeCapabilities(string? input)
    {
        var modality = ModelRatings.Modality(input);
        var models = providers.View.Models.ToDictionary(model => model.Id, StringComparer.Ordinal);
        var ratings = new ModelRatings(Snapshot, models);
        return MergeCapabilities(models.Values.SelectMany(model => ratings.Capabilities(model, modality)));
    }

    public async Task<object> NetworkCapabilitiesAsync(string? input, string? model, InferenceAccess access, CancellationToken cancellation)
    {
        var modality = ModelRatings.Modality(input);
        if (model is not null && !ProviderIdentity.PublicIdentifier(model))
            throw new PeerFailure(400, "Enter a valid model name or alias.");
        if (!ModelRatings.Allows(access, modality))
            throw new PeerFailure(403, "This credential does not allow the requested modality.");
        var (values, missing) = await QueryStatisticsAsync($"capabilities?modality={modality}",
            _ => Task.FromResult(ReadNodeCapabilities(modality)), cancellation);
        return new { Modality = modality, Models = MergeCapabilities(values.SelectMany(rows => rows))
            .Where(row => model is null || string.Equals(row.Name, model,
                row.Kind == "alias" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            .Select(row => new { row.Name, row.Kind, row.Rating }).ToArray(), Missing = missing };
    }

    private static RatedCapability[] MergeCapabilities(IEnumerable<RatedCapability> rows) => rows
        .Where(row => row is not null && row.Kind is "alias" or "model" && row.Rating is >= 0 and <= 5 && ProviderIdentity.PublicIdentifier(row.Name))
        .OrderByDescending(row => row.Revision).ThenBy(row => row.Name, StringComparer.Ordinal)
        .DistinctBy(row => (row.Kind, row.Kind == "alias" ? row.Name.ToUpperInvariant() : row.Name))
        .OrderBy(row => row.Name, StringComparer.Ordinal).ThenBy(row => row.Kind, StringComparer.Ordinal).ToArray();
}
