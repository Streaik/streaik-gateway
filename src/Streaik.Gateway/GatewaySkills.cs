using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Streaik.Providers;
using Streaik.Providers.OpenAI;
using Streaik.Tools;

namespace Streaik.Gateway;

public static partial class StreaikGateway
{
    private const string UploadProviderHeader = "X-Streaik-Provider";

    private static void MapSkills(IEndpointRouteBuilder endpoints)
    {
        // A separate route avoids reserving any valid native skill ID under /v1/skills.
        endpoints.MapGet("/api/skills/upload-targets", ListSkillUploadTargets).WithTags("Vercel")
            .Produces<SkillUploadTargets>().Produces(StatusCodes.Status401Unauthorized);
        var skills = endpoints.MapGroup("/v1/skills").WithTags("OpenAI");
        skills.MapGet("", GatewayHandler(ListSkillsAsync)).Produces<ProviderSkillPage<ProviderSkill>>();
        skills.MapPost("", GatewayHandler(UploadSkillAsync))
            .WithMetadata(new GatewayRequestBodyMetadata(typeof(SkillCreateBody), GatewayMultipartBody.SkillUpload)).Produces<ProviderSkill>();
        var skill = skills.MapGroup("/{skill_id}");
        skill.MapGet("", GatewayHandler(GetSkillAsync)).Produces<ProviderSkill>();
        skill.MapPost("", GatewayHandler(UpdateSkillAsync))
            .WithMetadata(new GatewayRequestBodyMetadata(typeof(SkillUpdateBody), null)).Produces<ProviderSkill>();
        skill.MapDelete("", GatewayHandler(DeleteSkillAsync)).Produces<DeletedSkill>();
        skill.MapGet("/content", GatewayHandler(DownloadSkillAsync)).Produces<byte[]>(200, "application/zip", "application/binary");
        skill.MapGet("/versions", GatewayHandler(ListSkillVersionsAsync)).Produces<ProviderSkillPage<ProviderSkillVersion>>();
        skill.MapPost("/versions", GatewayHandler(CreateSkillVersionAsync))
            .WithMetadata(new GatewayRequestBodyMetadata(typeof(SkillVersionCreateBody), GatewayMultipartBody.SkillVersionUpload)).Produces<ProviderSkillVersion>();
        skill.MapGet("/versions/{version}", GatewayHandler(GetSkillVersionAsync)).Produces<ProviderSkillVersion>();
        skill.MapDelete("/versions/{version}", GatewayHandler(DeleteSkillVersionAsync)).Produces<DeletedSkillVersion>();
        skill.MapGet("/versions/{version}/content", GatewayHandler(DownloadSkillAsync)).Produces<byte[]>(200, "application/zip", "application/binary");

        // Existing Streaik clients split the qualified ID into two segments. Keep those URLs callable.
        // Constraining the provider also disambiguates a legacy skill named "versions" from a native version URL.
        var legacy = skills.MapGroup(RoutePatternFactory.Parse("/{providerId}/{skillId}", defaults: null,
            parameterPolicies: new RouteValueDictionary { ["providerId"] = new LegacySkillProviderConstraint() })).ExcludeFromDescription();
        legacy.MapGet("/versions", GatewayHandler(ListSkillVersionsAsync));
        legacy.MapGet("/content", GatewayHandler(DownloadSkillAsync));
        legacy.MapGet("/versions/{version}/content", GatewayHandler(DownloadSkillAsync));
    }

    private sealed class LegacySkillProviderConstraint : IRouteConstraint
    {
        public bool Match(HttpContext? context, IRouter? router, string routeKey, RouteValueDictionary values, RouteDirection direction)
            => direction == RouteDirection.UrlGeneration || values[routeKey] is string provider
                && context?.RequestServices.GetService<IServiceProviderIsKeyedService>()?.IsKeyedService(typeof(ISkillReadProvider), provider) == true;
    }

    private static IEnumerable<string> SkillProviderIds(HttpContext context)
        => context.RequestServices.GetServices<ProviderRegistration>().Select(x => x.Id);

    private static bool CredentialFreeSkill(HttpContext context, string id)
        => context.RequestServices.GetService<IServiceProviderIsKeyedService>()?.IsKeyedService(typeof(ILocalFixtureProvider), id) == true;

    private static bool HasSkillAccess(HttpContext context, string id)
    {
        var credentials = context.RequestServices.GetService<IProviderCredentials>();
        if (context.RequestServices.GetService<IServiceProviderIsKeyedService>()?.IsKeyedService(typeof(IHostAuthenticatedSkillProvider), id) == true)
            return credentials is not IHeaderProviderCredentials && context.User.Identity?.IsAuthenticated == true;
        return CredentialFreeSkill(context, id) || !string.IsNullOrWhiteSpace(credentials?.GetApiKey(id));
    }

    private sealed record SkillUploadTargets(string[] Providers);

    private static IResult ListSkillUploadTargets(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (context.RequestServices.GetService<IProviderCredentials>() is IHeaderProviderCredentials
            || context.User.Identity?.IsAuthenticated != true) return Results.Unauthorized();

        var capabilities = context.RequestServices.GetRequiredService<IServiceProviderIsKeyedService>();
        var providers = SkillProviderIds(context).Where(id =>
            (capabilities.IsKeyedService(typeof(ISkillArchiveManagementProvider), id)
                || capabilities.IsKeyedService(typeof(ISkillManagementProvider), id)
                || capabilities.IsKeyedService(typeof(ISkillUploadProvider), id)) && HasSkillAccess(context, id));
        return Results.Ok(new SkillUploadTargets(providers.Order(StringComparer.Ordinal).ToArray()));
    }

    private static string SkillRouteValue(HttpContext context, string name)
        => context.Request.RouteValues[name] is string value && ValidSkillSegment(value) ? value
            : throw new ContractException($"Invalid {name}.");

    private static bool ValidSkillSegment(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && value is not ("." or "..")
            && !value.Any(c => char.IsControl(c) || c is '/' or '\\');

    private readonly record struct SkillRoute(string Provider, string Id, bool Qualified)
    {
        public string PublicId(string id) => Qualified ? $"{Provider}/{id}" : id;
        public T Require<T>(HttpContext context) where T : class
        {
            var service = context.RequestServices.GetKeyedService<T>(Provider)
                ?? throw new ContractException("The provider does not support this skill operation.", 404);
            if (!HasSkillAccess(context, Provider)) throw new ProviderCredentialException(Provider);
            return service;
        }
    }

    private static SkillRoute ResolveSkill(HttpContext context)
    {
        SkillRoute route;
        if (context.Request.RouteValues.ContainsKey("providerId"))
            route = new(SkillRouteValue(context, "providerId"), SkillRouteValue(context, "skillId"), true);
        else
        {
            var id = SkillRouteValue(context, "skill_id");
            if (id.Equals("providers", StringComparison.OrdinalIgnoreCase)) throw new ContractException("Unknown skill ID.", 404);
            // ASP.NET leaves encoded slashes in route values. Never decode the entire ID a second time.
            var separator = id.IndexOf("%2F", StringComparison.OrdinalIgnoreCase);
            route = separator < 0 ? new(OpenAIProvider.Id, id, false) : new(id[..separator], id[(separator + 3)..], true);
            if (!ValidSkillSegment(route.Provider) || !ValidSkillSegment(route.Id) || route.Id.Contains("%2F", StringComparison.OrdinalIgnoreCase))
                throw new ContractException("Invalid skill_id.");
        }
        context.Items[GatewayHeaderAuth.ActiveProvider] = route.Provider;
        return route;
    }

    private static bool UsesNativeSkillBearer(HttpContext context)
        => context.RequestServices.GetService<IProviderCredentials>() is IHeaderProviderCredentials
            && !context.Request.Headers.ContainsKey(UploadProviderHeader)
            && !SkillProviderIds(context).Any(id => context.Request.Headers.ContainsKey($"x-{id}-key"))
            && System.Net.Http.Headers.AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization.ToString(), out var auth)
            && auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(auth.Parameter);

    private static ProviderSkillScope SkillScope(HttpContext context)
        => context.RequestServices.GetService<IProviderCredentials>() is IHeaderProviderCredentials
            ? new(SkillScopeHeader(context, OpenAIProvider.ProjectHeader), SkillScopeHeader(context, OpenAIProvider.OrganizationHeader)) : default;

    private static string? SkillScopeHeader(HttpContext context, string name)
    {
        var values = context.Request.Headers[name];
        if (values.Count == 0) return null;
        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Length > 512 || values[0]!.Any(char.IsControl))
            throw new ContractException($"Invalid {name} header.");
        return values[0];
    }

    private static async Task ListSkillsAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        if (UsesNativeSkillBearer(context))
        {
            var route = new SkillRoute(OpenAIProvider.Id, "", false);
            context.Items[GatewayHeaderAuth.ActiveProvider] = route.Provider;
            var provider = route.Require<ISkillLifecycleProvider>(context);
            await WriteSkillsAsync(context, await provider.ListSkillPageAsync(SkillQuery(context, native: true), SkillScope(context), ct));
            return;
        }
        var query = SkillQuery(context, native: false);
        var (data, _) = await ReadQualifiedSkillsAsync(context, null, ct);
        var sorted = SortSkills(data.DistinctBy(x => x.Id), x => x.CreatedAt, x => x.Id, query.Order == "asc");
        await WriteSkillsAsync(context, SkillPage(sorted, x => x.Id, query.After, query.Limit));
    }

    internal static async Task<SkillDiscoveryCatalog> DiscoverHostedSkillsAsync(HttpContext context, CancellationToken ct)
    {
        var (data, incomplete) = await ReadQualifiedSkillsAsync(context, SkillDiscoveryCatalog.Limit, ct);
        return new(SortSkills(data, skill => skill.CreatedAt, skill => skill.Id, false)
            .Select(skill => new DiscoverableSkill(skill.Id, skill.Name, skill.Description,
                ValidSkillSegment(skill.DefaultVersion) ? skill.DefaultVersion : null)).ToArray(), incomplete);
    }

    private static async Task<(List<ProviderSkill> Skills, bool Incomplete)> ReadQualifiedSkillsAsync(HttpContext context, int? limit, CancellationToken ct)
    {
        var data = new List<ProviderSkill>();
        var seen = limit is null ? null : new HashSet<string>(StringComparer.Ordinal);
        var incomplete = false;
        foreach (var id in SkillProviderIds(context))
        {
            if (!HasSkillAccess(context, id) || context.RequestServices.GetKeyedService<ISkillReadProvider>(id) is not { } reader) continue;
            try
            {
                await foreach (var skill in reader.ListSkillsAsync(ct).WithCancellation(ct))
                {
                    if (!ValidSkillSegment(skill.Id)) continue;
                    var qualified = $"{id}/{skill.Id}";
                    if (seen is not null && !seen.Add(qualified)) continue;
                    if (data.Count == limit) return (data, true);
                    data.Add(skill with { Id = qualified });
                }
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error is ProviderRequestException or HttpRequestException or JsonException or IOException or OperationCanceledException)
            {
                incomplete = true;
                context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Streaik.Skills")
                    .LogWarning("Skill listing failed for {ProviderId}.", id);
            }
        }
        ct.ThrowIfCancellationRequested();
        return (data, incomplete);
    }

    private static async Task ListSkillVersionsAsync(HttpContext context)
    {
        var route = ResolveSkill(context);
        var ct = context.RequestAborted;
        var query = SkillQuery(context, native: !route.Qualified);
        if (!route.Qualified)
        {
            var provider = route.Require<ISkillLifecycleProvider>(context);
            await WriteSkillsAsync(context, await provider.ListSkillVersionPageAsync(route.Id, query, SkillScope(context), ct));
            return;
        }
        var reader = route.Require<ISkillReadProvider>(context);
        var data = new List<ProviderSkillVersion>();
        await foreach (var version in reader.ListSkillVersionsAsync(route.Id, ct).WithCancellation(ct))
            if (!string.IsNullOrWhiteSpace(version.Id) && ValidSkillSegment(version.Version))
                data.Add(version with { SkillId = route.PublicId(route.Id) });
        var sorted = SortSkills(data.DistinctBy(x => x.Id), x => x.CreatedAt, x => x.Id, query.Order == "asc");
        await WriteSkillsAsync(context, SkillPage(sorted, x => x.Id, query.After, query.Limit));
    }

    private static async Task GetSkillAsync(HttpContext context)
    {
        var route = ResolveSkill(context);
        var provider = route.Require<ISkillLifecycleProvider>(context);
        var skill = await provider.GetSkillAsync(route.Id, SkillScope(context), context.RequestAborted);
        await WriteSkillsAsync(context, QualifySkill(route, skill));
    }

    private static async Task UpdateSkillAsync(HttpContext context)
    {
        var route = ResolveSkill(context);
        var provider = route.Require<ISkillLifecycleProvider>(context);
        var body = await ReadAsync<SkillUpdateBody>(context, JsonSerializerOptions.Web);
        if (!ValidSkillSegment(body.DefaultVersion)) throw new ContractException("A valid 'default_version' is required.");
        var skill = await provider.UpdateSkillDefaultVersionAsync(route.Id, body.DefaultVersion!, SkillScope(context), context.RequestAborted);
        await WriteSkillsAsync(context, QualifySkill(route, skill));
    }

    private static async Task DeleteSkillAsync(HttpContext context)
    {
        var route = ResolveSkill(context);
        var provider = route.Require<ISkillLifecycleProvider>(context);
        var deleted = await provider.DeleteSkillAsync(route.Id, SkillScope(context), context.RequestAborted);
        await WriteSkillsAsync(context, deleted with { Id = route.PublicId(deleted.Id) });
    }

    private static async Task CreateSkillVersionAsync(HttpContext context)
    {
        var route = ResolveSkill(context);
        ProviderSkillVersion result;
        if (context.RequestServices.GetKeyedService<ISkillArchiveManagementProvider>(route.Provider) is not null)
        {
            var provider = route.Require<ISkillArchiveManagementProvider>(context);
            var (archive, setDefault) = await ReadSkillArchiveUploadAsync(context.Request, version: true, context.RequestAborted);
            result = await provider.CreateSkillVersionAsync(route.Id, archive, setDefault, context.RequestAborted);
        }
        else
        {
            var provider = route.Require<ISkillManagementProvider>(context);
            using var content = await ReadOpenAISkillUploadAsync(context.Request, version: true, allowRootManifest: true, context.RequestAborted);
            result = await provider.CreateSkillVersionAsync(route.Id, content, SkillScope(context), context.RequestAborted);
        }
        await WriteSkillsAsync(context, result with { SkillId = route.PublicId(result.SkillId) });
    }

    private static async Task GetSkillVersionAsync(HttpContext context)
    {
        var route = ResolveSkill(context);
        var provider = route.Require<ISkillLifecycleProvider>(context);
        var version = await provider.GetSkillVersionAsync(route.Id, SkillRouteValue(context, "version"), SkillScope(context), context.RequestAborted);
        await WriteSkillsAsync(context, version with { SkillId = route.PublicId(version.SkillId) });
    }

    private static async Task DeleteSkillVersionAsync(HttpContext context)
    {
        var route = ResolveSkill(context);
        var provider = route.Require<ISkillLifecycleProvider>(context);
        var deleted = await provider.DeleteSkillVersionAsync(route.Id, SkillRouteValue(context, "version"), SkillScope(context), context.RequestAborted);
        await WriteSkillsAsync(context, deleted);
    }

    private static async Task DownloadSkillAsync(HttpContext context)
    {
        var route = ResolveSkill(context);
        var version = context.Request.RouteValues.ContainsKey("version") ? SkillRouteValue(context, "version") : null;
        var archive = route.Qualified
            ? await route.Require<ISkillReadProvider>(context).DownloadSkillAsync(route.Id, version, context.RequestAborted)
            : await route.Require<ISkillLifecycleProvider>(context).DownloadSkillAsync(route.Id, version, SkillScope(context), context.RequestAborted);
        var mediaType = !route.Qualified && context.Request.GetTypedHeaders().Accept.Any(x =>
            x.MediaType.Equals("application/binary", StringComparison.OrdinalIgnoreCase) && x.Quality is not 0)
            ? "application/binary" : "application/zip";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        await Results.File(archive, mediaType, version is null ? $"{route.Id}.zip" : $"{route.Id}-{version}.zip").ExecuteAsync(context);
    }

    internal static async ValueTask<Stream> DownloadHostedSkillAsync(HttpContext context, SkillReference reference, CancellationToken ct)
    {
        if (reference.SkillId.Split('/') is not [var provider, var skill] || !ValidSkillSegment(provider) || !ValidSkillSegment(skill)
            || reference.Version is { } version && !ValidSkillSegment(version))
            throw new ContractException("A hosted skill reference needs a provider-qualified skill ID and an optional version.");
        var reader = context.RequestServices.GetKeyedService<ISkillReadProvider>(provider)
            ?? throw new ContractException("The provider does not support skill reads.", 404);
        // Keep the inference provider binding intact; cross-provider skill reads need that provider's scoped credential.
        if (!HasSkillAccess(context, provider)) throw new ProviderCredentialException(provider);
        var archive = await reader.DownloadSkillAsync(skill, reference.Version, ct);
        return new MemoryStream(archive, writable: false);
    }

    private static async Task UploadSkillAsync(HttpContext context)
    {
        var credentials = context.RequestServices.GetService<IProviderCredentials>();
        var headers = context.Request.Headers;
        var selector = headers[UploadProviderHeader];
        string id;
        var native = UsesNativeSkillBearer(context);
        if (native)
        {
            id = OpenAIProvider.Id;
            context.Items[GatewayHeaderAuth.ActiveProvider] = id;
        }
        else if (credentials is IHeaderProviderCredentials)
        {
            var selected = SkillProviderIds(context).Where(p => headers.ContainsKey($"x-{p}-key")).ToArray();
            if (selector.Count == 1 && selector[0] is { } local && selected.Length == 0 && CredentialFreeSkill(context, local)) id = local;
            else
            {
                if (selector.Count != 0) throw new ContractException("Select an upload destination with its provider key header only.");
                if (selected.Length != 1) throw new ContractException("Send exactly one provider key header for this upload.");
                id = selected[0];
            }
        }
        else
        {
            if (context.User.Identity?.IsAuthenticated != true) throw new ContractException("Skill uploads require authentication.", 401);
            if (selector.Count != 1 || !SkillProviderIds(context).Contains(selector[0], StringComparer.Ordinal))
                throw new ContractException($"Select a registered provider with {UploadProviderHeader}.");
            id = selector[0]!;
        }

        var route = new SkillRoute(id, "", !native);
        // With an explicit destination, do not mark ActiveProvider; the bearer is not the selected upstream key.
        ProviderSkill skill;
        if (context.RequestServices.GetKeyedService<ISkillArchiveManagementProvider>(id) is not null)
        {
            var provider = route.Require<ISkillArchiveManagementProvider>(context);
            var (archive, _) = await ReadSkillArchiveUploadAsync(context.Request, version: false, context.RequestAborted);
            skill = await provider.CreateSkillAsync(archive, context.RequestAborted);
        }
        else if (context.RequestServices.GetKeyedService<ISkillManagementProvider>(id) is { } management)
        {
            if (!HasSkillAccess(context, id)) throw new ProviderCredentialException(id);
            using var content = await ReadOpenAISkillUploadAsync(context.Request, version: false, allowRootManifest: native, context.RequestAborted);
            skill = await management.CreateSkillAsync(content, SkillScope(context), context.RequestAborted);
        }
        else
        {
            var provider = context.RequestServices.GetKeyedService<ISkillUploadProvider>(id)
                ?? throw new ContractException("The selected provider does not accept skill uploads.", 404);
            if (!HasSkillAccess(context, id)) throw new ProviderCredentialException(id);
            var archive = await ReadSkillUploadAsync(context.Request, context.RequestAborted);
            skill = await provider.UploadSkillAsync(archive, context.RequestAborted);
        }
        await WriteSkillsAsync(context, QualifySkill(route, skill));
    }

    private static ProviderSkill QualifySkill(SkillRoute route, ProviderSkill skill)
        => ValidSkillSegment(skill.Id) ? skill with { Id = route.PublicId(skill.Id) }
            : throw new ContractException("The provider returned an invalid skill ID.", 502);

    private static async Task<byte[]> ReadSkillUploadAsync(HttpRequest request, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) || !string.Equals(type.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new ContractException("Expected multipart/form-data with a ZIP file in 'files'.", 415);
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrWhiteSpace(boundary) || boundary.Length > 70) throw new ContractException("Invalid multipart boundary.");
        if (request.ContentLength > SkillArchiveLimits.MaxBytes + 16384) throw new ContractException("Skill ZIP is too large.", 413);
        try
        {
            var reader = new MultipartReader(boundary, request.Body) { BodyLengthLimit = SkillArchiveLimits.MaxBytes + 1L };
            var part = await reader.ReadNextSectionAsync(ct);
            if (part is null || !ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition)
                || !disposition.IsFileDisposition() || HeaderUtilities.RemoveQuotes(disposition.Name).Value != "files")
                throw new ContractException("Send exactly one ZIP file in 'files'.");
            using var data = new MemoryStream();
            var buffer = new byte[65536];
            for (int read; (read = await part.Body.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, SkillArchiveLimits.MaxBytes + 1L - data.Length)), ct)) != 0;)
            {
                if (data.Length + read > SkillArchiveLimits.MaxBytes) throw new ContractException("Skill ZIP is too large.", 413);
                data.Write(buffer, 0, read);
            }
            if (await reader.ReadNextSectionAsync(ct) is not null) throw new ContractException("Send exactly one ZIP file in 'files'.");
            using var zip = new ZipArchive(data, ZipArchiveMode.Read, leaveOpen: true);
            ValidateSkillZip(zip);
            return data.ToArray();
        }
        catch (Exception error) when (error is IOException or InvalidDataException) { throw new ContractException("Invalid skill ZIP or multipart upload."); }
    }

    private static void ValidateSkillZip(ZipArchive zip, bool allowRootManifest = false)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? root = null;
        var manifests = 0;
        var expanded = 0L;
        var rootManifest = allowRootManifest && zip.GetEntry("SKILL.md") is { Length: > 0 };
        foreach (var entry in zip.Entries)
        {
            var path = entry.FullName.EndsWith('/') ? entry.FullName[..^1] : entry.FullName;
            var segments = path.Split('/');
            if (path.Length > 512 || segments.Any(part => !ValidSkillSegment(part) || part.Contains(':'))
                || !names.Add(path) || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new ContractException("The skill ZIP contains an unsafe or duplicate path.");
            root ??= segments[0];
            if (!rootManifest && (root != segments[0] || (segments.Length == 1 && !entry.FullName.EndsWith('/'))))
                throw new ContractException("The ZIP must contain a single skill folder.");
            if ((rootManifest ? path == "SKILL.md" : segments.Length == 2 && segments[1] == "SKILL.md") && entry.Length > 0) manifests++;
            if (names.Count > SkillArchiveLimits.MaxFiles * 2 || entry.Length > SkillArchiveLimits.MaxBytes - expanded)
                throw new ContractException("Expanded skill ZIP exceeds the archive limits.", 413);
            expanded += entry.Length;
        }
        if (manifests != 1) throw new ContractException("The skill folder must contain SKILL.md.");
    }

    private static ProviderSkillQuery SkillQuery(HttpContext context, bool native)
    {
        var query = context.Request.Query;
        int? limit = null;
        if (query.TryGetValue("limit", out var values))
        {
            if (values.Count != 1 || !int.TryParse(values[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
                || number < 0 || native && number > 100)
                throw new ContractException(native ? "'limit' must be an integer from 0 to 100." : "'limit' must be a nonnegative integer.");
            limit = number;
        }
        var order = query["order"];
        if (native && order.Count != 0 && (order.Count != 1 || order[0] is not ("asc" or "desc")))
            throw new ContractException("'order' must be 'asc' or 'desc'.");
        var after = query["after"];
        if (native && after.Count > 1) throw new ContractException("Send at most one 'after' cursor.");
        return new(after.FirstOrDefault(), limit, order.ToString().ToLowerInvariant() switch { "asc" => "asc", "desc" => "desc", _ => null });
    }

    private static IOrderedEnumerable<T> SortSkills<T>(IEnumerable<T> items, Func<T, long?> date, Func<T, string> id, bool asc)
        => (asc ? items.OrderBy(date) : items.OrderByDescending(date)).ThenBy(id, StringComparer.Ordinal);

    private static ProviderSkillPage<T> SkillPage<T>(IEnumerable<T> sorted, Func<T, string> id, string? after, int? limit)
    {
        var all = sorted.ToList();
        var offset = after is null ? 0 : all.FindIndex(x => id(x) == after) + 1;
        var page = all.Skip(offset).Take(limit ?? all.Count).ToArray();
        return new(page, page.Length == 0 ? "" : id(page[0]), page.Length == 0 ? "" : id(page[^1]), offset + page.Length < all.Count);
    }

    private static Task WriteSkillsAsync<T>(HttpContext context, T data)
    {
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(data, JsonSerializerOptions.Web, context.RequestAborted);
    }

    private sealed record SkillUpdateBody([property: JsonPropertyName("default_version"), JsonRequired] string DefaultVersion);
    private sealed record SkillCreateBody(JsonElement Files);
    private sealed record SkillVersionCreateBody(JsonElement Files, bool? Default);
}
