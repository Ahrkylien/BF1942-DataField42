// The parts of an admin page that show what a job or an upload produced, marked with data-region.
//
// They are fetched from the server again and swapped in; everything around them is left exactly as
// it is, so nothing reloads and nothing the person was doing is lost.
(() => {
    'use strict';

    window.AdminPage = window.AdminPage ?? {};

    window.AdminPage.refreshRegions = async () => {
        const regions = document.querySelectorAll('[data-region]');
        if (!regions.length) return;

        const response = await fetch(location.href, { headers: { Accept: 'text/html' } });
        if (!response.ok) return;

        const fresh = new DOMParser().parseFromString(await response.text(), 'text/html');
        for (const region of regions) {
            const replacement = fresh.querySelector(`[data-region="${CSS.escape(region.dataset.region)}"]`);
            if (replacement) region.replaceWith(replacement);
        }
    };
})();
