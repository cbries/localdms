using Dms.Core.Domain;

namespace Dms.Infrastructure.Extraction;

public sealed class ExtractorRegistry(IEnumerable<IDocumentExtractor> extractors)
{
    private readonly IReadOnlyList<IDocumentExtractor> _extractors = extractors.ToList();

    public IDocumentExtractor? Find(FileFormat format) => _extractors.FirstOrDefault(e => e.CanHandle(format));
}
