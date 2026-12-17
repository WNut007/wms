// MOCKUP (waiting for OK): report page state. Data is rendered server-side by ReportAuditMockController.
window.reportPage = function () {
    var now = function () { var d = new Date(); return ('0' + d.getDate()).slice(-2) + '/' + ('0' + (d.getMonth() + 1)).slice(-2) + ' ' + ('0' + d.getHours()).slice(-2) + ':' + ('0' + d.getMinutes()).slice(-2); };
    return {
        range: '14', tq: '', sched: false, asOf: now(),
        refresh: function () { this.asOf = now(); this.mock('ดึงรายงานใหม่ตามตัวกรอง (ตัวอย่าง)'); },
        mock: function (m) { if (window.oms && oms.toast) oms.toast(m + ' · ตัวอย่างหน้าจอ'); },
    };
};
