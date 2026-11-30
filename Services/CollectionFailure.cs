using System.ComponentModel;
using System.Management;

namespace ServerMonitoringWeb.Services;

internal static class CollectionFailure
{
    // Never include arbitrary exception messages, paths, arguments, or raw
    // child output. Type and numeric codes are enough to identify the failure.
    internal static uint GetCode(Exception ex) => ex switch
    {
        ManagementException management => unchecked((uint)(int)management.ErrorCode),
        Win32Exception { NativeErrorCode: > 0 and <= 65535 } win32 =>
            0x80070000u | (uint)win32.NativeErrorCode,
        _ => unchecked((uint)ex.HResult)
    };

    internal static bool IsCredentialRejection(uint? code) =>
        code is 0x8007052Eu or 0x80070775u;

    public static string Describe(Exception ex)
    {
        if (ex is CollectorProcessException collectorFailure)
        {
            // This exception is constructed only from fixed labels and safe codes.
            return collectorFailure.Message;
        }

        uint code = GetCode(ex);

        var native = ex is Win32Exception win32
            ? $", Win32 error {win32.NativeErrorCode}"
            : "";

        var hint = code switch
        {
            0x80070775 => "Account locked out.",
            0x80070020 => "Sharing violation. Check another writer or file lock.",
            0x80070021 => "Lock violation. Check another writer or file lock.",
            0x80070070 => "Disk full. Check available storage.",
            _ when ex is System.Text.Json.JsonException => "Invalid JSON. Preserve the file and check approved recovery procedures.",
            0x8007052E => "Invalid username or password.",
            0x80070005 => "Access denied. Check permissions for this stage.",
            0x80041003 => "WMI access denied. Check WMI/DCOM permissions.",
            0x80041064 => "WMI rejected explicit credentials for a local connection.",
            0x800706BA => "RPC server unavailable.",
            0x800706BE => "RPC communication failed.",
            0x80041010 => "WMI class not found.",
            0x00040004 => "WMI query timed out.",
            _ when ex is TimeoutException => "Operation timed out.",
            _ when ex is Win32Exception { NativeErrorCode: 5 } => "Access denied. Check permissions for this stage.",
            _ when ex is Win32Exception { NativeErrorCode: 2 or 3 } => "Executable or path not found.",
            _ => "Check the operation and application configuration."
        };

        return $"{ex.GetType().Name}, 0x{code:X8}{native}: {hint}";
    }
}
