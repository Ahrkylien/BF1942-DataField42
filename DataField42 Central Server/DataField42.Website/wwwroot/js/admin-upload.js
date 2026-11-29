// The file transfer upload form.
//
// The archive runs to several gigabytes, so each chosen file is sent on its own as the plain body
// of a request, with XMLHttpRequest, which reports how much has gone out. Posting the form the
// ordinary way would leave the person on a blank page for minutes with nothing to go by, and makes
// the server buffer the whole multipart body to a temporary file before it can read it.
//
// The form still works on its own without script, which is what its action is for. This takes it
// over: a bar fills while the bytes go out, and when the server answers, the parts of the page that
// show the result are swapped in. The form is one of those parts, so it is looked up again on every
// use rather than held onto.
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

    // Sends one file as the whole request body. `onSent` is called with how many of its bytes have
    // gone out so far, which the caller adds to what the files before it already sent.
    const send = (form, file, onSent) => new Promise((resolve, reject) => {
        const request = new XMLHttpRequest();

        request.upload.addEventListener('progress', progress => onSent(progress.loaded));

        request.addEventListener('load', () => {
            onSent(file.size);

            let body = {};
            try {
                body = JSON.parse(request.responseText);
            } catch { /* An error page rather than an answer; the status says enough. */ }

            if (request.status < 200 || request.status >= 300) {
                reject(new Error(body.error ?? `The upload failed (${request.status}).`));
                return;
            }

            resolve(body.message ?? `Uploaded ${file.name}.`);
        });

        request.addEventListener('error', () => reject(new Error('Could not reach the server.')));
        request.addEventListener('abort', () => reject(new Error('The upload was stopped.')));

        request.open('POST', `${form.action}/${file.field}`);
        request.setRequestHeader('Accept', 'application/json');
        request.setRequestHeader('Content-Type', 'application/octet-stream');
        request.setRequestHeader('RequestVerificationToken', form.querySelector('[name="__RequestVerificationToken"]').value);
        request.send(file.body);
    });

    document.addEventListener('submit', async event => {
        const form = event.target;
        if (!form.matches?.('[data-upload-form]')) return;

        const files = [...form.querySelectorAll('input[type="file"]')]
            .filter(input => input.files.length > 0)
            .map(input => ({ field: input.name, body: input.files[0], name: input.files[0].name, size: input.files[0].size }));

        if (!files.length) return; // Nothing chosen: let the server answer with its own complaint.

        event.preventDefault();

        const total = files.reduce((sum, file) => sum + file.size, 0);
        const bar = form.querySelector('.uploadProgress');
        const fill = form.querySelector('.uploadBarFill');
        const state = form.querySelector('.uploadState');
        const started = performance.now();

        form.querySelector('button[type="submit"]').disabled = true;
        showMessage('');
        bar.hidden = false;
        fill.style.width = '0%';
        state.textContent = `Uploading ${size(total)}…`;

        const report = sent => {
            const percentage = (sent / total) * 100;
            fill.style.width = `${percentage}%`;

            const seconds = (performance.now() - started) / 1000;
            const speed = seconds > 0 ? sent / seconds : 0;
            const remaining = speed > 0 ? duration((total - sent) / speed) : '';

            state.textContent = `${size(sent)} of ${size(total)} (${Math.round(percentage)}%)`
                + (speed > 0 ? ` — ${size(speed)}/s` : '')
                + (remaining ? ` — ${remaining} left` : '');
        };

        try {
            const messages = [];
            let done = 0;

            for (const file of files) {
                messages.push(await send(form, file, sent => report(done + sent)));
                done += file.size;
            }

            // The last byte is out, but the server is still reading the rules and the archive.
            state.textContent = 'Uploaded. The server is reading it…';
            await window.AdminPage.refreshRegions();
            settle();
            showMessage(`${messages.join(' ')} Review the preview below before applying.`, '#57a857');
        } catch (error) {
            settle();
            showMessage(error.message);
        }
    });
})();
