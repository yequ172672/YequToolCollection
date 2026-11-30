namespace YequToolCollection.Features.StartMenu;

internal static class StartMenuErrors
{
    private sealed record ErrorText(string Key, object[] Arguments);

    public static Exception WithMessage(Exception exception, string key, params object[] arguments)
    {
        exception.Data[typeof(ErrorText)] = new ErrorText(key, arguments);
        return exception;
    }

    public static string Describe(Exception exception, Func<string, string> text) =>
        exception.Data[typeof(ErrorText)] is ErrorText error
            ? string.Format(text(error.Key), error.Arguments)
            : exception.Message;
}
