namespace WMS.Web.ViewModels.Oms;

/// <summary>
/// One KPI filter card above an OMS list grid (label + status pill, big count, caption, line-art).
/// Clicking the card loads the grid filtered to <see cref="Url"/>; the selected card is highlighted.
/// Tone is one of acc / err / warn / info / ok (theme tokens), Art is a case in _OmsKpiArt.
/// </summary>
public sealed record OmsKpiCard(
    string Label, string Pill, string Tone, int Count, string Unit,
    string Caption, string Art, string Url, bool Selected);
