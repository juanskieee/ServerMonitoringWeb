using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ServerMonitoringWeb.Services;

internal static class WindowsLogon
{
    // Authenticate the configured account and obtain a token with outbound
    // credentials. NEW_CREDENTIALS would retain the original local identity.
    private const int NetworkCleartext = 8;
    private const int DefaultProvider = 0;

    internal static bool IsQualifiedUsername(string? username)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Any(char.IsControl))
            return false;

        var separator = username.IndexOf('\\');
        if (separator >= 0)
        {
            return separator > 0 && separator < username.Length - 1 &&
                separator == username.LastIndexOf('\\');
        }

        var at = username.IndexOf('@');
        return at > 0 && at < username.Length - 1 && at == username.LastIndexOf('@');
    }

    internal static void RunImpersonated(WmiImpersonationCredentials credentials, Action action)
    {
        if (!IsQualifiedUsername(credentials.Username) ||
            string.IsNullOrEmpty(credentials.Password) || credentials.Password.Contains('\0'))
        {
            throw new InvalidOperationException("Invalid WMI impersonation configuration.");
        }

        var separator = credentials.Username.IndexOf('\\');
        var domain = separator < 0 ? null : credentials.Username[..separator];
        var user = credentials.Username[(separator + 1)..];
        if (!LogonUser(user, domain, credentials.Password, NetworkCleartext, DefaultProvider, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using (token)
            WindowsIdentity.RunImpersonated(token, action);
    }

    [DllImport("advapi32.dll", EntryPoint = "LogonUserW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUser(
        string username, string? domain, string password, int logonType,
        int logonProvider, out SafeAccessTokenHandle token);
}

internal sealed class WmiImpersonationCredentials
{
    public required string Username { get; init; }
    public required string Password { get; init; }
}
