namespace WMS.Common.Inventory;

// Raised when a put into a bin breaks its limits (THROW 50010..50014 in StockRepository).
// Derives from InvalidOperationException so existing controllers that surface
// InvalidOperationException messages show it to the operator unchanged.
public sealed class LocationCapacityException : InvalidOperationException
{
    public LocationCapacityException(string message, Exception? inner = null) : base(message, inner) { }

    public const int FirstErrorNumber = 50010;
    public const int LastErrorNumber = 50014;
}

// Raised when an allocation lock could not be taken in time (another allocation of the
// same order / SKU pool is still running).
public sealed class AllocationBusyException : InvalidOperationException
{
    public AllocationBusyException(string message, Exception? inner = null) : base(message, inner) { }
    public const int ErrorNumber = 50020;
}
