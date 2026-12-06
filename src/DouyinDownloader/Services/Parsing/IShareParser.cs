using DouyinDownloader.Models;

namespace DouyinDownloader.Services.Parsing;

public interface IShareParser
{
    bool CanHandle(string text);

    Task<WorkInfo> ParseAsync(string text, CancellationToken cancellationToken = default);
}
