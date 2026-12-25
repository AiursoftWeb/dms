(function () {
    function bindClickableRows() {
        document.querySelectorAll('.clickable-row[data-href]').forEach(function (row) {
            if (row.dataset.clickableRowBound) {
                return;
            }
            row.dataset.clickableRowBound = 'true';
            row.addEventListener('click', function (event) {
                const target = event.target;
                if (!target.matches('a, a *, button, button *')) {
                    window.location.href = row.dataset.href;
                }
            });
        });
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', bindClickableRows);
    } else {
        bindClickableRows();
    }
})();
