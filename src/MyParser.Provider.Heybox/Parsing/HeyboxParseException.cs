namespace MyParser.Provider.Heybox.Parsing;

public sealed class HeyboxParseException(string message, Exception? innerException = null,
    ProviderFailureKind failureKind = ProviderFailureKind.Parse) : Exception(message, innerException), IProviderClassifiedException
{
    public ProviderFailureKind FailureKind => failureKind;
}
