using Distributish.Storage;
using tusdotnet.Stores;

namespace Distributish.Management;

internal sealed class TusUploadContentStore(TusDiskStore store, DataRootOptions options) : IUploadContentStore
{
    public async Task<long?> GetOffsetAsync(string uploadId, CancellationToken cancellationToken)
    {
        if (!await store.FileExistAsync(uploadId, cancellationToken))
        {
            return null;
        }

        try
        {
            return await store.GetUploadOffsetAsync(uploadId, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            // The finalizer can move a completed payload between the existence check and offset read.
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    public async Task DeleteAsync(string uploadId, CancellationToken cancellationToken)
    {
        await store.DeleteFileAsync(uploadId, cancellationToken);
    }

    public Task<string?> GetContentPathAsync(string uploadId, CancellationToken cancellationToken) =>
        Task.FromResult<string?>(Path.Combine(options.UploadsPath, uploadId));
}
