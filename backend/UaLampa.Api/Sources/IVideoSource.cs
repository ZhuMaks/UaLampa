using UaLampa.Api.Models;

namespace UaLampa.Api.Sources;

public interface IVideoSource
{
    string Name { get; }
    bool IsEnabled { get; }
    Task<SourceSearchResult> SearchAsync(MediaRequest request, CancellationToken cancellationToken);
}