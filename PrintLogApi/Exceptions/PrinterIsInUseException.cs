namespace PrintLogApi.Services;

internal class PrinterIsInUseException : Exception
{
    public PrinterIsInUseException()
    {
    }

    public PrinterIsInUseException(string message) : base(message)
    {
    }

    public PrinterIsInUseException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
