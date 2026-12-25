namespace PrintLogApi.Services;

internal class FilamentIsInUseException : Exception
{
    public FilamentIsInUseException()
    {
    }

    public FilamentIsInUseException(string message) : base(message)
    {
    }

    public FilamentIsInUseException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
