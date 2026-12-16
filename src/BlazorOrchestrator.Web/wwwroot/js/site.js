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

window.downloadFileFromStream = async (fileName, contentStreamReference) => {
    const arrayBuffer = await contentStreamReference.arrayBuffer();
    const blob = new Blob([arrayBuffer]);
    const url = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = url;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
    URL.revokeObjectURL(url);
};

// SimpleBlazorMonaco never disposes its editors, so release any whose host left the DOM.
(() => {
    const editors = new Set();
    let monacoInstance;

    const disposeDetachedEditors = () => {
        for (const editor of editors) {
            if (editor.getDomNode()?.isConnected) continue;
            const model = editor.getModel();
            editor.dispose();
            if (model && !model.isDisposed() && !model.isAttachedToEditor()) {
                model.dispose();
            }
            editors.delete(editor);
        }
    };

    Object.defineProperty(window, 'monaco', {
        configurable: true,
        get: () => monacoInstance,
        set: (value) => {
            monacoInstance = value;
            value?.editor?.onDidCreateEditor((editor) => {
                disposeDetachedEditors();
                editor.updateOptions({ automaticLayout: true });
                editors.add(editor);
            });
        }
    });
})();
