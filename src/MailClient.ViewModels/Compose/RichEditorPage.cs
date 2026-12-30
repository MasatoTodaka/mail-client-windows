using System.Security.Cryptography;

namespace MailClient.ViewModels.Compose;

// The page a message is written in when it has formatting. To the app it says "ready", "send",
// "files" (with the files dropped) and "changed:" followed by the content. The app posts the
// content to show, and calls take() for the latest (null = nothing was changed) and insert(html).
public static class RichEditorPage
{
    public static string Create(bool isDark)
    {
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return Page.Replace("{nonce}", nonce).Replace("{theme}", isDark ? "dark" : "light");
    }

    // The policy keeps anything pasted in from running, or from loading something from elsewhere.
    private const string Page = """
        <!DOCTYPE html>
        <html lang="ja" class="{theme}">
        <head>
        <meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-{nonce}'; style-src 'unsafe-inline'; img-src data: blob:; form-action 'none'; base-uri 'none'">
        <style>
        html { --bar: #f7f7f7; --line: #d9d9d9; --text: #1b1b1b; --hover: #e6e6e6; --accent: #005fb8; }
        html.dark { --bar: #2b2b2b; --line: #454545; --text: #f3f3f3; --hover: #3d3d3d; --accent: #60cdff; }
        * { box-sizing: border-box; }
        body { margin: 0; height: 100vh; display: flex; flex-direction: column; font: 14px 'Segoe UI Variable', 'Yu Gothic UI', Meiryo, sans-serif; border: 1px solid var(--line); border-radius: 4px; overflow: hidden; }
        #bar, #link { display: flex; flex-wrap: wrap; gap: 2px; padding: 4px; background: var(--bar); color: var(--text); border-bottom: 1px solid var(--line); align-items: center; }
        #link[hidden] { display: none; }
        button { font: inherit; color: inherit; background: none; border: 0; border-radius: 4px; min-width: 32px; height: 30px; padding: 0 8px; }
        button:hover { background: var(--hover); }
        button[aria-pressed=true] { background: var(--hover); color: var(--accent); }
        button:focus-visible, #address:focus-visible { outline: 2px solid var(--accent); }
        #address { font: inherit; flex: 1; min-width: 120px; height: 30px; padding: 0 8px; color: var(--text); background: transparent; border: 1px solid var(--line); border-radius: 4px; }
        #address.wrong { border-color: #c42b1c; }
        #editor { flex: 1; overflow: auto; padding: 10px 12px; outline: none; background: #fff; color: #000; line-height: 1.5; overflow-wrap: anywhere; }
        #editor img { max-width: 100%; height: auto; }
        #editor a { color: #0563c1; }
        #editor blockquote { margin: 0 0 0 4px; padding-left: 10px; border-left: 2px solid #bbb; color: #555; }
        </style>
        </head>
        <body>
        <div id="bar" role="toolbar" aria-label="書式">
        <button type="button" data-command="bold" title="太字 (Ctrl+B)" aria-label="太字"><b>B</b></button>
        <button type="button" data-command="italic" title="斜体 (Ctrl+I)" aria-label="斜体"><i>I</i></button>
        <button type="button" data-command="underline" title="下線 (Ctrl+U)" aria-label="下線"><u>U</u></button>
        <button type="button" data-command="insertUnorderedList" title="箇条書き">・箇条書き</button>
        <button type="button" data-command="insertOrderedList" title="番号付きの箇条書き">1. 番号</button>
        <button type="button" id="addLink" title="リンク (Ctrl+K)">リンク</button>
        <button type="button" id="addImage" title="画像を入れる。コピーした画像の貼り付けもできます">画像</button>
        <button type="button" id="clear" title="選んだ部分の書式を消す">書式を消す</button>
        <input type="file" id="file" accept="image/*" multiple hidden>
        </div>
        <div id="link" hidden>
        <input id="address" placeholder="https://" aria-label="リンク先のアドレス" spellcheck="false">
        <button type="button" id="setLink">設定</button>
        <button type="button" id="removeLink">リンクを外す</button>
        <button type="button" id="cancelLink">キャンセル</button>
        </div>
        <div id="editor" contenteditable="true" role="textbox" aria-multiline="true" aria-label="本文"></div>
        <script nonce="{nonce}">
        'use strict';
        const $ = id => document.getElementById(id), editor = $('editor'), app = window.chrome.webview;
        const maxWidth = 1600;
        let isEdited = false, timer = 0, range = null;

        window.take = () => isEdited ? editor.innerHTML : null;
        editor.addEventListener('input', () => {
            isEdited = true;
            clearTimeout(timer);
            timer = setTimeout(() => app.postMessage('changed:' + editor.innerHTML), 300);
        });
        app.addEventListener('message', e => {
            clearTimeout(timer);
            isEdited = false;
            editor.innerHTML = e.data;
            editor.scrollTop = 0;
            editor.focus();
            const start = document.createRange();
            start.setStart(editor.firstElementChild ?? editor, 0);
            getSelection().removeAllRanges();
            getSelection().addRange(start);
        });

        document.execCommand('defaultParagraphSeparator', false, 'div');
        const run = (command, value) => { editor.focus(); document.execCommand(command, false, value); update(); };
        const buttons = [...document.querySelectorAll('[data-command]')];
        const update = () => buttons.forEach(b => b.setAttribute('aria-pressed', document.queryCommandState(b.dataset.command)));
        document.addEventListener('selectionchange', update);
        $('bar').addEventListener('mousedown', e => e.preventDefault()); // keeps the selection
        buttons.forEach(b => b.addEventListener('click', () => run(b.dataset.command)));
        $('clear').addEventListener('click', () => { run('removeFormat'); });

        const remember = () => {
            const selection = getSelection();
            range = selection.rangeCount && editor.contains(selection.anchorNode) ? selection.getRangeAt(0).cloneRange() : null;
        };
        const restore = () => {
            editor.focus();
            if (range) {
                getSelection().removeAllRanges();
                getSelection().addRange(range);
            }
        };
        const linkAt = node => (node?.nodeType === 1 ? node : node?.parentElement)?.closest('#editor a');
        const openLink = () => {
            remember();
            $('address').value = linkAt(range?.startContainer)?.getAttribute('href') ?? '';
            $('address').classList.remove('wrong');
            $('link').hidden = false;
            $('address').focus();
        };
        const closeLink = () => { $('link').hidden = true; restore(); };
        const selectWholeLink = () => {
            const link = linkAt(getSelection().anchorNode);
            if (link && getSelection().isCollapsed)
                getSelection().selectAllChildren(link);
        };
        // Called by the app: puts it where the cursor is or was, or at the start.
        window.insert = html => {
            $('link').hidden = true;
            if (!editor.contains(getSelection().anchorNode))
                restore();
            run('insertHTML', html);
        };
        const setLink = () => {
            let address = $('address').value.trim();
            if (/^[^\s@:\/]+@[^\s@]+$/.test(address))
                address = 'mailto:' + address;
            else if (address && !/^(https?|mailto):/i.test(address) && !/^[a-z][a-z0-9+.-]*:(?!\d)/i.test(address))
                address = 'https://' + address;
            if (!/^(https?:\/\/[^\s\/]|mailto:\S)/i.test(address) || !URL.canParse(address)) {
                $('address').classList.add('wrong');
                return;
            }
            closeLink();
            selectWholeLink();
            if (getSelection().isCollapsed) {
                const link = document.createElement('a');
                link.href = address;
                link.textContent = address.replace(/^mailto:/i, '');
                run('insertHTML', link.outerHTML + '&nbsp;');
            } else {
                run('createLink', address);
            }
        };
        $('addLink').addEventListener('click', openLink);
        $('setLink').addEventListener('click', setLink);
        $('cancelLink').addEventListener('click', closeLink);
        $('removeLink').addEventListener('click', () => { closeLink(); selectWholeLink(); run('unlink'); });
        $('address').addEventListener('keydown', e => {
            if (e.key === 'Enter' && !e.isComposing && !e.ctrlKey) { e.preventDefault(); setLink(); }
            if (e.key === 'Escape') closeLink();
        });

        const isPicture = file => file.type.startsWith('image/') && file.type !== 'image/svg+xml';
        const readAsUrl = blob => new Promise((resolve, reject) => {
            const reader = new FileReader();
            reader.onload = () => resolve(reader.result);
            reader.onerror = () => reject(reader.error);
            reader.readAsDataURL(blob);
        });
        // Photos are far larger than a message needs, and not every mail app knows the newer formats.
        const toUrl = async file => {
            const bitmap = await createImageBitmap(file);
            if (bitmap.width <= maxWidth && ['image/png', 'image/jpeg', 'image/gif'].includes(file.type))
                return readAsUrl(file);
            const canvas = document.createElement('canvas'), scale = Math.min(1, maxWidth / bitmap.width);
            canvas.width = Math.round(bitmap.width * scale);
            canvas.height = Math.max(1, Math.round(bitmap.height * scale));
            canvas.getContext('2d').drawImage(bitmap, 0, 0, canvas.width, canvas.height);
            return canvas.toDataURL(file.type === 'image/jpeg' ? 'image/jpeg' : 'image/png', 0.88);
        };
        const insertPictures = async files => {
            remember();
            for (const file of files) {
                try {
                    const image = document.createElement('img');
                    image.src = await toUrl(file);
                    restore();
                    run('insertHTML', image.outerHTML);
                    remember();
                } catch {
                    app.postMessage('failed');
                }
            }
        };
        $('addImage').addEventListener('click', () => { remember(); $('file').click(); });
        $('file').addEventListener('change', async () => {
            const files = [...$('file').files];
            $('file').value = '';
            restore();
            await insertPictures(files);
        });
        editor.addEventListener('paste', e => {
            const pictures = [...e.clipboardData.files].filter(isPicture), html = e.clipboardData.getData('text/html');
            // Office adds a picture of what was copied to the text; only a picture by itself is meant as one.
            const hasText = new DOMParser().parseFromString(html, 'text/html').body.textContent.trim() || e.clipboardData.getData('text/plain').trim();
            if (pictures.length && !hasText) {
                e.preventDefault();
                insertPictures(pictures);
            }
        });
        document.addEventListener('dragover', e => {
            if (e.dataTransfer.types.includes('Files'))
                e.preventDefault();
        });
        document.addEventListener('drop', e => {
            const files = [...e.dataTransfer.files];
            if (!files.length)
                return;
            e.preventDefault();
            const at = document.caretRangeFromPoint(e.clientX, e.clientY), others = files.filter(f => !isPicture(f));
            if (at && editor.contains(at.startContainer)) {
                getSelection().removeAllRanges();
                getSelection().addRange(at);
            }
            if (others.length)
                app.postMessageWithAdditionalObjects('files', others);
            insertPictures(files.filter(isPicture));
        });
        document.addEventListener('keydown', e => {
            if (!e.ctrlKey || e.isComposing)
                return;
            if (e.key === 'Enter') { e.preventDefault(); app.postMessage('send'); }
            if (e.key === 'k') { e.preventDefault(); openLink(); }
        });
        app.postMessage('ready');
        </script>
        </body>
        </html>
        """;
}
