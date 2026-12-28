using PrintLogApi.Models;
using PrintLogApi.Models.DTOs.PrinterMaintenance;
using PrintLogApi.Models.SortEnums;
using PrintLogApi.Workspaces;

namespace PrintLogApi.Services;

public interface IPrinterMaintenanceService
{
    Task<PrinterMaintenance> AddEntry(AddPrinterMaintenanceDto dto, WorkspaceCaller caller);
    Task DeleteMaintenanceEntry(PrinterMaintenance entry);
    Task<List<PrinterMaintenance>> GetEntriesByPrinterId(long printerId);
    Task<PrinterMaintenance?> GetEntryById(Guid id);
    Task<string[]> GetMaintenanceCategories(long workspaceId);
    Task<PagedList<PrinterMaintenanceDto>> GetPrinterMaintenanceInWorkspace(long workspaceId, SortDirection sortDirection, PrinterMaintenanceSortColumn sortColumn, int pageNumber, int pageSize, string? searchText, long[] filterByPrinterIds, bool? includeDone = true, bool? includeNotDone = true);
    /// <summary>
    /// The printer an entry is being saved against, with its category (the response shows it) and
    /// without the filament loaded on it, which nothing about maintenance needs.
    /// </summary>
    Task<Printer?> GetTargetPrinter(long printerId);

    Task<PrinterMaintenance> UpdateEntry(Guid id, PutPrinterMaintenanceDto dto, WorkspaceCaller caller);
}
