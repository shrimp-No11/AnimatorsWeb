(function () {
    'use strict';

    var input = document.getElementById('arFilter');
    var onlyImportant = document.getElementById('arOnlyImportant');
    var table = document.getElementById('arFullTable');

    if (!input || !onlyImportant || !table) {
        return;
    }

    var rows = table.querySelectorAll('tbody tr');
    var rowList = [];

    for (var i = 0; i < rows.length; i++) {
        rowList.push(rows[i]);
    }

    function applyFilter() {
        var query = input.value.replace(/^\s+|\s+$/g, '').toLowerCase();
        var importantOnly = onlyImportant.checked;

        for (var j = 0; j < rowList.length; j++) {
            var row = rowList[j];
            var nameCell = row.cells[0];
            var name = nameCell && nameCell.textContent
                ? nameCell.textContent.toLowerCase()
                : '';
            var matchesName = !query || name.indexOf(query) !== -1;
            var matchesImportant = !importantOnly || row.getAttribute('data-important') === '1';

            row.style.display = matchesName && matchesImportant ? '' : 'none';
        }
    }

    input.addEventListener('input', applyFilter);
    onlyImportant.addEventListener('change', applyFilter);
})();
