using DouyinDownloader.Models;
using DouyinDownloader.Services;

namespace DouyinDownloader.Services.Parsing;

public sealed class ShareParserRouter
{
    private readonly List<IShareParser> _parsers = [];

    public ShareParserRouter Register(IShareParser parser)
    {
        _parsers.Add(parser);
        return this;
    }

    public Task<WorkInfo> ParseAsync(string text, CancellationToken cancellationToken = default)
    {
        foreach (var parser in _parsers)
        {
            if (parser.CanHandle(text))
            {
                return parser.ParseAsync(text, cancellationToken);
            }
        }

        throw new MediaException("未识别的分享链接。");
    }
}
