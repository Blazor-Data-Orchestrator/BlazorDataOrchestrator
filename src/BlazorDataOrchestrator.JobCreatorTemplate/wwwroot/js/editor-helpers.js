window.downloadFileFromUrl = async (url, fileName) => {
    if (typeof url !== 'string' || !url.startsWith('/') || url.startsWith('//')) {
        return { ok: false, status: 0 };
    }

    let resolvedUrl;
    try {
        resolvedUrl = new URL(url, window.location.origin);
        if (resolvedUrl.origin !== window.location.origin) {
            return { ok: false, status: 0 };
        }
    } catch {
        return { ok: false, status: 0 };
    }

    let objectUrl;
    let anchor;
    try {
        const response = await fetch(resolvedUrl.href, { credentials: 'same-origin' });
        if (!response.ok) {
            return { ok: false, status: response.status };
        }

        const disposition = response.headers.get('Content-Disposition');
        let downloadName = fileName;
        if (disposition) {
            const encodedName = disposition.match(/filename\*\s*=\s*(?:UTF-8'')?([^;]+)/i);
            const plainName = disposition.match(/filename\s*=\s*(?:"((?:\\.|[^"])*)"|([^;]*))/i);

            try {
                downloadName = encodedName
                    ? decodeURIComponent(encodedName[1].trim().replace(/^['"]|['"]$/g, ''))
                    : plainName
                        ? (plainName[1] ?? plainName[2]).trim().replace(/^['"]|['"]$/g, '').replace(/\\(.)/g, '$1')
                        : fileName;
            } catch {
                downloadName = fileName;
            }
        }

        const blob = await response.blob();
        objectUrl = URL.createObjectURL(blob);
        anchor = document.createElement('a');
        anchor.href = objectUrl;
        anchor.download = downloadName;
        anchor.style.display = 'none';
        document.body.appendChild(anchor);
        anchor.click();

        return { ok: true, status: response.status };
    } catch {
        return { ok: false, status: 0 };
    } finally {
        if (objectUrl) {
            URL.revokeObjectURL(objectUrl);
        }
        anchor?.remove();
    }
};

(() => {
    const enableAutomaticLayout = (editor) => {
        editor.updateOptions({ automaticLayout: true });

        if (typeof ResizeObserver === 'undefined') return;

        const schedule = window.requestAnimationFrame ?? ((callback) => callback());
        schedule(() => {
            const host = editor.getDomNode?.()?.parentElement;
            if (!host || typeof editor.layout !== 'function') return;

            const observer = new ResizeObserver(() => editor.layout());
            observer.observe(host);
            editor.onDidDispose?.(() => observer.disconnect());
        });
    };

    const configureEditors = (monacoInstance) => {
        if (!monacoInstance?.editor) return;

        monacoInstance.editor.getEditors?.().forEach((editor) => {
            enableAutomaticLayout(editor);
        });
        monacoInstance.editor.onDidCreateEditor((editor) => {
            enableAutomaticLayout(editor);
        });
    };

    if (window.monaco?.editor) {
        configureEditors(window.monaco);
        return;
    }

    let monacoInstance;
    Object.defineProperty(window, 'monaco', {
        configurable: true,
        get: () => monacoInstance,
        set: (value) => {
            monacoInstance = value;
            configureEditors(value);
        }
    });
})();

// Force Monaco editor to re-layout after programmatic code updates
window.forceMonacoLayout = function () {
    if (typeof monaco !== 'undefined' && monaco.editor) {
        var editors = monaco.editor.getEditors();
        if (editors && editors.length > 0) {
            editors.forEach(function (editor) {
                editor.layout();
            });
        }
    }
};
