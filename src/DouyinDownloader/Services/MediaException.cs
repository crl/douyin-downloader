namespace DouyinDownloader.Services;

public class MediaException : Exception
{
    public MediaException(string message) : base(message)
    {
    }

    public MediaException(string message, Exception inner) : base(message, inner)
    {
    }
}
