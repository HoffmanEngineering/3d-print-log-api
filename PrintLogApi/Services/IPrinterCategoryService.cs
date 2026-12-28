using PrintLogApi.Models;

namespace PrintLogApi.Services;

public interface IPrinterCategoryService
{
    Task<PrinterCategory?> get(string nickname);
}
