// All browser-side behaviour. No inline scripts are used, so the Content-Security-Policy can forbid them.
(function () {
  'use strict';

  const csrfToken = () => document.querySelector('meta[name="csrf-token"]')?.content ?? '';

  document.addEventListener('click', event => {
    const target = event.target instanceof Element ? event.target : null;
    if (!target) return;

    // A citation number in an answer opens the matching source below it.
    const cite = target.closest('a.cite');
    if (cite) {
      event.preventDefault();
      document.getElementById(cite.getAttribute('href').slice(1))?.click();
      return;
    }

    switch (target.closest('[data-action]')?.dataset.action) {
      case 'toggle-theme': {
        const root = document.documentElement;
        const dark = root.dataset.theme ? root.dataset.theme === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches;
        root.dataset.theme = dark ? 'light' : 'dark';
        try { localStorage.setItem('documind.theme', root.dataset.theme); } catch (e) { /* not saved */ }
        break;
      }
      case 'logout': {
        const form = document.createElement('form');
        form.method = 'post';
        form.action = '/account/logout';
        const token = document.createElement('input');
        token.type = 'hidden';
        token.name = '__RequestVerificationToken';
        token.value = csrfToken();
        form.append(token);
        document.body.append(form);
        form.submit();
        break;
      }
      case 'reload':
        location.reload();
        break;
    }
  });

  // Enter sends, Shift+Enter adds a line.
  document.addEventListener('keydown', event => {
    const box = event.target;
    if (box instanceof HTMLTextAreaElement && box.dataset.submit && event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      document.getElementById(box.dataset.submit)?.click();
    }
  });

  function send(file, url, ref, id) {
    return new Promise(resolve => {
      const request = new XMLHttpRequest();
      let lastReport = 0;
      request.upload.addEventListener('progress', e => {
        const now = Date.now();
        if (e.lengthComputable && now - lastReport > 200) {
          lastReport = now;
          ref.invokeMethodAsync('OnUploadProgress', id, Math.round(e.loaded * 100 / e.total));
        }
      });
      const finish = (ok, message) => ref.invokeMethodAsync('OnUploadFinished', id, ok, message).finally(resolve);
      request.addEventListener('load', () => {
        if (request.status >= 200 && request.status < 300) return finish(true, null);
        let message = null;
        try { message = JSON.parse(request.responseText).detail; } catch (e) { /* not JSON */ }
        finish(false, message ?? (request.status === 413 ? 'The file is too large.' : request.status === 429 ? 'Too many uploads. Wait a minute and try again.' : 'The upload failed.'));
      });
      request.addEventListener('error', () => finish(false, 'The upload was interrupted. Check the file size and your connection.'));
      request.open('POST', url);
      request.setRequestHeader('X-CSRF-TOKEN', csrfToken());
      const form = new FormData();
      form.append('file', file, file.name);
      request.send(form);
    });
  }

  // One file at a time, so progress is easy to follow and the server is never flooded.
  let queue = Promise.resolve();
  async function upload(files, options, ref, replaceId) {
    const list = Array.from(files);
    if (list.length > options.maxFiles) {
      await ref.invokeMethodAsync('OnUploadRejected', `Select up to ${options.maxFiles} files at a time.`);
      return;
    }
    for (const file of list) {
      const id = crypto.randomUUID();
      await ref.invokeMethodAsync('OnUploadQueued', id, file.name, file.size);
      const extension = file.name.includes('.') ? file.name.slice(file.name.lastIndexOf('.')).toLowerCase() : '';
      if (!options.extensions.includes(extension)) {
        await ref.invokeMethodAsync('OnUploadFinished', id, false, `This file type is not supported. Use ${options.extensions.join(', ')}.`);
      } else if (file.size > options.maxBytes) {
        await ref.invokeMethodAsync('OnUploadFinished', id, false, `The file is larger than the ${Math.round(options.maxBytes / 1048576)} MB limit.`);
      } else if (file.size === 0) {
        await ref.invokeMethodAsync('OnUploadFinished', id, false, 'The file is empty.');
      } else {
        const url = options.url + (replaceId ? `?replace=${encodeURIComponent(replaceId)}` : '');
        queue = queue.then(() => send(file, url, ref, id));
      }
    }
  }

  window.DocuMind = {
    attachUpload(zone, input, ref, options) {
      if (!zone || zone.dataset.attached) return;
      zone.dataset.attached = 'true';
      const over = on => event => { event.preventDefault(); zone.classList.toggle('dragging', on); };
      zone.addEventListener('dragenter', over(true));
      zone.addEventListener('dragover', over(true));
      zone.addEventListener('dragleave', over(false));
      zone.addEventListener('drop', event => {
        over(false)(event);
        if (event.dataTransfer?.files.length) upload(event.dataTransfer.files, options, ref, null);
      });
      input.addEventListener('change', () => {
        if (input.files.length) upload(input.files, options, ref, null);
        input.value = '';
      });
    },
    replaceFile(ref, options, documentId) {
      const input = document.createElement('input');
      input.type = 'file';
      input.accept = options.extensions.join(',');
      input.addEventListener('change', () => { if (input.files.length) upload([input.files[0]], options, ref, documentId); });
      input.click();
    },
    // Follows a growing answer only while the reader is already at the end.
    scrollToEnd(element, force) {
      if (element && (force || element.scrollHeight - element.scrollTop - element.clientHeight < 160)) {
        element.scrollTop = element.scrollHeight;
      }
    },
    scrollIntoView(id) {
      document.getElementById(id)?.scrollIntoView({ block: 'center' });
    },
    async copy(text) {
      try { await navigator.clipboard.writeText(text); return true; } catch (e) { return false; }
    },
    focus(element) {
      element?.focus();
    }
  };
})();
