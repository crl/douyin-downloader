using DouyinDownloader.Models;
using DouyinDownloader.Services;

namespace DouyinDownloader.Services.Parsing;

public sealed class DouyinShareParser : IShareParser
{
    private readonly DouyinClient _client;

    public DouyinShareParser(DouyinClient client)
    {
        _client = client;
    }

    public bool CanHandle(string text) => DouyinClient.ExtractShareUrl(text) is not null;

    public Task<WorkInfo> ParseAsync(string text, CancellationToken cancellationToken = default)
        => _client.ParseAsync(text, cancellationToken);
}