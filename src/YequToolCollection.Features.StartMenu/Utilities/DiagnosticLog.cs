using System.Diagnostics;

namespace YequToolCollection.Features.StartMenu.Utilities;

internal static class DiagnosticLog
{
    public static void Write(string message) => Trace.WriteLine(message, "Start Menu");
}
