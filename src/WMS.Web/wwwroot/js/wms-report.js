// Report pages (/Report/Stock|Orders|Kpi): data is rendered server-side by WmsReportController; filters reload the page.
window.reportPage = function (o) {
    return {
        range: (o && o.range) || '14', own: (o && o.own) || '', tq: '',
        qs: function () { return 'range=' + encodeURIComponent(this.range) + (this.own ? '&own=' + encodeURIComponent(this.own) : ''); },
        go: function () { location.search = this.qs(); },
    };
};
