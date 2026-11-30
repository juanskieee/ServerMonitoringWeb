namespace ServerMonitoringWeb.Models;

// Safe display-only diagnostic; not a raw log message or exception object.
public sealed record BrowserDiagnostic(string Category, string Level, string Message);
