using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Distributish.Storage;

namespace Distributish.Security;

internal static class AdminTotpSecretFile
{
    public static string GetPath(DataRootOptions storage) =>
        Path.Combine(storage.RootPath, "secrets", "admin-totp.secret");

    public static string? Read(DataRootOptions storage)
    {
        try
        {
            return File.ReadAllText(GetPath(storage)).TrimEnd('\r', '\n');
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static string GetOrCreate(DataRootOptions storage)
    {
        var existing = Read(storage);
        if (existing is not null)
            return existing;

        var path = GetPath(storage);
        var directory = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var secret = Base32.Encode(RandomNumberGenerator.GetBytes(20));
        var temporaryPath = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        var file = CreatePrivateFile(temporaryPath);
        try
        {
            using (file)
            {
                file.Write(Encoding.ASCII.GetBytes(secret));
                file.Flush(flushToDisk: true);
            }

            try
            {
                File.Move(temporaryPath, path, overwrite: false);
                return secret;
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another setup process finished first. Pair with its fully written key.
                return File.ReadAllText(path).TrimEnd('\r', '\n');
            }
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var permissions = new FileSecurity();
            permissions.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            permissions.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
                4096, FileOptions.None, permissions);
        }

        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }
}
