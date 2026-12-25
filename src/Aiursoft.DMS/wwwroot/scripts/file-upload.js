import Uploader from './uploader.js';

function initFileUploads() {
    document.querySelectorAll('[data-file-upload]').forEach(function (container) {
        if (container.dataset.uploaderInitialized) {
            return;
        }
        container.dataset.uploaderInitialized = 'true';

        const fileInputEl = container.querySelector('input[type="file"]');
        const progressEl = container.querySelector('.progress');
        const progressbarEl = container.querySelector('.progress-bar');
        const addressInputEl = container.querySelector('input[type="text"]');
        if (!fileInputEl || !progressEl || !progressbarEl || !addressInputEl) {
            return;
        }

        const loc = container.querySelector('[data-upload-localization]')?.dataset || {};

        new Uploader({
            fileInput: $(fileInputEl),
            progress: $(progressEl),
            progressbar: $(progressbarEl),
            addressInput: $(addressInputEl),
            sizeInMb: Number(container.dataset.sizeInMb || 0),
            validExtensions: (container.dataset.validExtensions || '').split(' ').filter(Boolean),
            uploadUrl: container.dataset.uploadUrl || ''
        }).init({
            messages: {
                'default': loc.msgDefault || '',
                'replace': loc.msgReplace || '',
                'remove': loc.msgRemove || '',
                'error': loc.msgError || ''
            },
            error: {
                'fileSize': loc.errFileSize || '',
                'minWidth': loc.errMinWidth || '',
                'maxWidth': loc.errMaxWidth || '',
                'minHeight': loc.errMinHeight || '',
                'maxHeight': loc.errMaxHeight || '',
                'imageFormat': loc.errImageFormat || '',
                'fileExtension': loc.errFileExtension || ''
            }
        });
    });
}

if (document.readyState === 'complete') {
    initFileUploads();
} else {
    window.addEventListener('load', initFileUploads);
}
