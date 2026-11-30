using System.ComponentModel;
using System.Management;

namespace ServerMonitoringWeb.Services;

internal static class CollectionFailure
{
    // Never include arbitrary exception messages, paths, arguments, or raw
    // child output. Type and numeric codes are enough to identify the failure.
    public static string Describe(Exception ex)
    {
        if (ex is CollectorProcessException collectorFailure)
        {
            // This exception is constructed only from fixed labels and safe codes.
            return collectorFailure.Message;
        }

        uint code = ex is ManagementException managementException
            ? unchecked((uint)(int)managementException.ErrorCode)
            : unchecked((uint)ex.HResult);

        var native = ex is Win32Exception win32
            ? $", Win32 error {win32.NativeErrorCode}"
            : "";

        var hint = code switch
        {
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
