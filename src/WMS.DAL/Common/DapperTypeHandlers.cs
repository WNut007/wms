using System.Data;
using System.Runtime.CompilerServices;
using Dapper;

namespace WMS.DAL.Common;

// Dapper (2.1.x) cannot send DateOnly as a parameter: it throws
// NotSupportedException ("The member OrderDate of type System.DateOnly cannot be
// used as a parameter value"). Entities such as SalesOrder.OrderDate and the lot
// dates are DateOnly, so creating a sales order failed on a real database; the
// controller tests mock the repositories and never saw it. Registered once when
// this assembly loads, so every repository gets it without startup wiring.
internal static class DapperTypeHandlers
{
    [ModuleInitializer]
    internal static void Register()
    {
        SqlMapper.AddTypeHandler(new DateOnlyHandler());
    }

    private sealed class DateOnlyHandler : SqlMapper.TypeHandler<DateOnly>
    {
        public override void SetValue(IDbDataParameter parameter, DateOnly value)
        {
            parameter.DbType = DbType.Date;
            parameter.Value = value.ToDateTime(TimeOnly.MinValue);
        }

        public override DateOnly Parse(object value) => value switch
        {
            DateOnly d => d,
            DateTime dt => DateOnly.FromDateTime(dt),
            _ => DateOnly.FromDateTime(Convert.ToDateTime(value)),
        };
    }
}
