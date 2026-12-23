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
    Task<PrinterMaintenance> UpdateEntry(Guid id, PutPrinterMaintenanceDto dto, WorkspaceCaller caller);
}
