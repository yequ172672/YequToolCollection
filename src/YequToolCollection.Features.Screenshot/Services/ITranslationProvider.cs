using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface ITranslationProvider
{
    TranslationProviderKind Kind { get; }

    // Return exactly one string per input, in input order, even for repeated text.
    Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts,
        string? sourceLanguage, string targetLanguage, CancellationToken cancellationToken);
}
