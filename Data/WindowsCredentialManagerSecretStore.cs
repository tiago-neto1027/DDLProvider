using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DatabaseDdlMcp.Config;

namespace DatabaseDdlMcp.Data;

public interface IConnectionSecretStore
{
    string Resolve(string credentialTarget);
    void Store(string credentialTarget, string connectionString);
    void Delete(string credentialTarget);
}

/// <summary>
/// Reads connection strings from the current Windows user's Generic Credentials.
/// Credential targets are references; secret values are never read from appsettings.
/// </summary>
public sealed class WindowsCredentialManagerSecretStore : IConnectionSecretStore
{
    private const uint GenericCredentialType = 1;
    private const int ErrorNotFound = 1168;
    private const int MaximumCredentialBlobSize = 5 * 512;

    public void Store(string credentialTarget, string connectionString)
    {
        CredentialTargetName.Validate(credentialTarget, "Credential target");
        EnsureOwnedTarget(credentialTarget);
        if (!OperatingSystem.IsWindows())
        {
            throw new ConfigurationException("Connection strings require Windows Credential Manager on this installation.");
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ConfigurationException("The connection string cannot be empty.");
        }

        var bytes = Encoding.UTF8.GetBytes(connectionString);
        if (bytes.Length > MaximumCredentialBlobSize)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new ConfigurationException("The connection string exceeds the Windows Credential Manager size limit (2560 UTF-8 bytes).");
        }

        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new NativeCredential
            {
                Type = GenericCredentialType,
                TargetName = credentialTarget,
                Comment = "Database DDL MCP connection string",
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = 2,
                UserName = Environment.UserName
            };

            if (!CredWrite(ref credential, 0))
            {
                throw new ConfigurationException($"Windows Credential Manager could not store entry '{credentialTarget}' (error {Marshal.GetLastWin32Error()}).");
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            for (var index = 0; index < bytes.Length; index++) Marshal.WriteByte(blob, index, 0);
            Marshal.FreeHGlobal(blob);
        }
    }

    public void Delete(string credentialTarget)
    {
        CredentialTargetName.Validate(credentialTarget, "Credential target");
        EnsureOwnedTarget(credentialTarget);
        if (!OperatingSystem.IsWindows())
        {
            throw new ConfigurationException("Connection strings require Windows Credential Manager on this installation.");
        }

        if (CredDelete(credentialTarget, GenericCredentialType, 0)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != ErrorNotFound)
        {
            throw new ConfigurationException($"Windows Credential Manager could not remove entry '{credentialTarget}' (error {error}).");
        }
    }

    public string Resolve(string credentialTarget)
    {
        CredentialTargetName.Validate(credentialTarget, "Credential target");
        EnsureOwnedTarget(credentialTarget);
        if (!OperatingSystem.IsWindows())
        {
            throw new ConfigurationException("Connection strings require Windows Credential Manager on this installation.");
        }

        if (!CredRead(credentialTarget, GenericCredentialType, 0, out var credentialPointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNotFound)
            {
                throw new ConfigurationException($"Windows Credential Manager entry '{credentialTarget}' was not found. Store it as a Generic Credential for the current Windows user.");
            }

            throw new ConfigurationException($"Windows Credential Manager could not read entry '{credentialTarget}' (error {error}).");
        }

        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(credentialPointer);
            if (credential.CredentialBlobSize == 0 || credential.CredentialBlobSize > MaximumCredentialBlobSize)
            {
                throw new ConfigurationException($"Windows Credential Manager entry '{credentialTarget}' is empty or has an unsupported size.");
            }

            var bytes = new byte[credential.CredentialBlobSize];
            try
            {
                Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
                var value = Encoding.UTF8.GetString(bytes);
                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new ConfigurationException($"Windows Credential Manager entry '{credentialTarget}' is empty.");
                }

                return value;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bytes);
            }
        }
        finally
        {
            CredFree(credentialPointer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] public string? UserName;
    }

    private static void EnsureOwnedTarget(string credentialTarget)
    {
        if (!credentialTarget.StartsWith("DatabaseDdlMcp/Databases/", StringComparison.Ordinal))
        {
            throw new ConfigurationException("Credential targets must use the DatabaseDdlMcp/Databases/ prefix.");
        }
    }

    [DllImport("Advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("Advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredWrite(ref NativeCredential credential, uint flags);

    [DllImport("Advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("Advapi32.dll", EntryPoint = "CredFree", SetLastError = false)]
    private static extern void CredFree(IntPtr credential);
}
