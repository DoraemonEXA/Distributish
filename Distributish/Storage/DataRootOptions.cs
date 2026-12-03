namespace Distributish.Storage;

public sealed class DataRootOptions
{
    public required string RootPath { get; init; }

    public string DatabasePath => Path.Combine(RootPath, "distributish.db");

    public string LogosPath => Path.Combine(RootPath, "logos");

    public string KeysPath => Path.Combine(RootPath, "keys");
    public string ManifestsPath => Path.Combine(RootPath, "manifests");

    public string UploadsPath => Path.Combine(RootPath, "uploads");

    public string ArtifactsPath => Path.Combine(RootPath, "artifacts");

    internal string GetArtifactPath(string storageKey)
    {
        if (string.IsNullOrWhiteSpace(storageKey) || storageKey is "." or ".." || Path.GetFileName(storageKey) != storageKey)
            throw new IOException("Invalid artifact storage key.");
        return Path.Combine(ArtifactsPath, storageKey);
    }
}
