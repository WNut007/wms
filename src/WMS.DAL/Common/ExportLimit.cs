namespace WMS.DAL.Common;

// Excel exports read the whole filtered list in one page of up to Max rows (list screens page 25-100 at a time).
// More than Max -> the file says so in its last row (WMS.Web Services/Wms/WmsXlsx) instead of cutting silently.
public static class ExportLimit
{
    public const int Max = 20000;
}
