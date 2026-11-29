// The file transfer upload form: the archive runs to several gigabytes, so the upload is sent with
// XMLHttpRequest, which reports how much has gone out, instead of letting the browser post the form
// and leave the person on a blank page for minutes with nothing to go by.
//
// The form works on its own as an ordinary post. This takes it over: a bar fills while the bytes go
// out, and when the server answers, the parts of the page that show the result are swapped in. The
// form is one of those parts, so it is looked up again on every use rather than held onto.
(() => {
    'use strict';

    const units = ['B', 'KB', 'MB', 'GB', 'TB'];

    const size = bytes => {
        let value = bytes;
        let unit = 0;
        while (value >= 1024 && unit < units.length - 1) {
            value /= 1024;
            unit++;
        }
        return `${value.toFixed(unit === 0 ? 0 : 1)} ${units[unit]}`;
    };

    const duration = seconds => {
        if (!isFinite(seconds) || seconds < 0) return '';
        const whole = Math.round(seconds);
        if (whole < 60) return `${whole}s`;
        const minutes = Math.floor(whole / 60);
        if (minutes < 60) return `${minutes}m ${whole % 60}s`;
        return `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
    };

    const current = () => document.querySelector('[data-upload-form]');

    const showMessage = (text, color) => {
        const message = current()?.querySelector('.uploadMessage');
        if (!message) return;
        message.textContent = text ?? '';
        message.style.color = color ?? '#ab0909';
        message.hidden = !text;
    };

    // Puts the form back in its waiting state: no bar, and the button ready again.
    const settle = () => {
        const form = current();
        if (!form) return;
        form.querySelector('.uploadProgress').hidden = true;
        form.querySelector('button[type="submit"]').disabled = false;
    };

    document.addEventListener('submit', event => {
        const form = event.target;
        if (!form.matches?.('[data-upload-form]')) return;

        const files = [...form.querySelectorAll('input[type="file"]')].flatMap(input => [...input.files]);
        if (!files.length) return; // Nothing chosen: let the server answer with its own complaint.

        event.preventDefault();

        const total = files.reduce((sum, file) => sum + file.size, 0);
        const bar = form.querySelector('.uploadProgress');
        const fill = form.querySelector('.uploadBarFill');
        const state = form.querySelector('.uploadState');
        const request = new XMLHttpRequest();
        const started = performance.now();

        form.querySelector('button[type="submit"]').disabled = true;
        showMessage('');
        bar.hidden = false;
        fill.style.width = '0%';
        state.textContent = `Uploading ${size(total)}…`;

        request.upload.addEventListener('progress', progress => {
            const percentage = progress.lengthComputable ? (progress.loaded / progress.total) * 100 : 0;
            fill.style.width = `${percentage}%`;

            const seconds = (performance.now() - started) / 1000;
            const speed = seconds > 0 ? progress.loaded / seconds : 0;
            const left = speed > 0 && progress.lengthComputable ? (progress.total - progress.loaded) / speed : NaN;
            const remaining = duration(left);

            state.textContent = `${size(progress.loaded)} of ${size(progress.total)} (${Math.round(percentage)}%)`
                + (speed > 0 ? ` — ${size(speed)}/s` : '')
                + (remaining ? ` — ${remaining} left` : '');
        });

        // The last byte is out, but the server is still saving the archive and reading the rules.
        request.upload.addEventListener('load', () => {
            fill.style.width = '100%';
            state.textContent = 'Uploaded. The server is saving it…';
        });

        request.addEventListener('load', async () => {
            let body = {};
            try {
                body = JSON.parse(request.responseText);
            } catch { /* An error page rather than an answer; the status says enough. */ }

            if (request.status < 200 || request.status >= 300) {
                settle();
                showMessage(body.error ?? `The upload failed (${request.status}).`);
                return;
            }

            state.textContent = '';
            await window.AdminPage.refreshRegions();
            settle();
            showMessage(body.message ?? 'Uploaded.', '#57a857');
        });

        request.addEventListener('error', () => {
            settle();
            showMessage('Could not reach the server.');
        });

        request.addEventListener('abort', () => {
            settle();
            showMessage('The upload was stopped.');
        });

        request.open('POST', form.action);
        request.setRequestHeader('Accept', 'application/json');
        request.send(new FormData(form));
    });
})();
