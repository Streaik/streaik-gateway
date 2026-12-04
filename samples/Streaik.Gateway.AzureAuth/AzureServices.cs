using System.Text.RegularExpressions;
using Azure.Identity;
using Azure.Storage.Blobs;
using Streaik.Providers.Azure;

namespace Streaik.Gateway.AzureAuth;

internal static partial class AzureServices
{
    public static void Add(IServiceCollection services, IConfigurationSection section)
    {
        var speechSection = section.GetSection("Speech");
        AzureSpeechOptions? speech = null;
        if (speechSection.Exists())
        {
            speech = speechSection.Get<AzureSpeechOptions>() ?? new();
            if (!Region().IsMatch(speech.Region) || !ValidKey(speech.ApiKey))
                throw new InvalidOperationException("AIServices:Azure:Speech requires Region and ApiKey.");
            if (!Locale().IsMatch(speech.DefaultLocale) || speech.DefaultVoice is { } voice && !Voice().IsMatch(voice))
                throw new InvalidOperationException("AIServices:Azure:Speech has an invalid DefaultLocale or DefaultVoice.");
        }

        var translatorSection = section.GetSection("Translator");
        AzureTranslatorOptions? translator = null;
        if (translatorSection.Exists())
        {
            translator = translatorSection.Get<AzureTranslatorOptions>() ?? new();
            if (!ValidKey(translator.ApiKey) || translator.Region is { Length: > 0 } region && !Region().IsMatch(region))
                throw new InvalidOperationException("AIServices:Azure:Translator requires ApiKey and accepts an optional Region.");
        }

        var storageSection = section.GetSection("SkillsStorage");
        IAzureSkillStore? store = null;
        if (storageSection.Exists())
        {
            var storage = storageSection.Get<SkillsStorageOptions>() ?? new();
            if (!Uri.TryCreate(storage.ServiceUri, UriKind.Absolute, out var service) || service.Scheme != Uri.UriSchemeHttps
                || service.HostNameType != UriHostNameType.Dns || service.AbsolutePath != "/" || !service.IsDefaultPort
                || service.UserInfo.Length != 0 || service.Query.Length != 0 || service.Fragment.Length != 0
                || !Container().IsMatch(storage.ContainerName) || storage.ContainerName.Contains("--", StringComparison.Ordinal))
                throw new InvalidOperationException("AIServices:Azure:SkillsStorage requires an HTTPS storage service origin and valid ContainerName.");
            if (storage.ManagedIdentityClientId is { Length: > 0 } clientId && !Guid.TryParse(clientId, out _))
                throw new InvalidOperationException("AIServices:Azure:SkillsStorage:ManagedIdentityClientId must be a client ID GUID.");

            var identity = string.IsNullOrEmpty(storage.ManagedIdentityClientId) ? ManagedIdentityId.SystemAssigned
                : ManagedIdentityId.FromUserAssignedClientId(storage.ManagedIdentityClientId);
            var client = new BlobServiceClient(service, new ManagedIdentityCredential(identity), new BlobClientOptions
            {
                Diagnostics = { IsLoggingContentEnabled = false }
            });
            store = new AzureBlobSkillStore(client.GetBlobContainerClient(storage.ContainerName));
        }

        services.AddAzure(speech, translator, store);
    }

    private sealed class SkillsStorageOptions
    {
        public string ServiceUri { get; set; } = "";
        public string ContainerName { get; set; } = "";
        public string? ManagedIdentityClientId { get; set; }
    }

    private static bool ValidKey(string key) => !string.IsNullOrWhiteSpace(key) && key.Length <= 512 && !key.Any(char.IsWhiteSpace) && !key.Any(char.IsControl);
    [GeneratedRegex(@"\A[a-z][a-z0-9]{1,39}\z", RegexOptions.CultureInvariant)] private static partial Regex Region();
    [GeneratedRegex(@"\A[A-Za-z]{2,8}(?:-[a-zA-Z0-9]{1,8}){0,3}\z", RegexOptions.CultureInvariant)] private static partial Regex Locale();
    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,128}\z", RegexOptions.CultureInvariant)] private static partial Regex Voice();
    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{1,61}[a-z0-9]\z", RegexOptions.CultureInvariant)] private static partial Regex Container();
}
