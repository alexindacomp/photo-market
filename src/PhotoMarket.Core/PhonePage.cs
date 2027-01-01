using System.Net;
using System.Text;

namespace PhotoMarket.Core;

/// <summary>The page a phone opens from the QR code. Everything is inside one response, no internet is needed.</summary>
internal static class PhonePage
{
    public static string Render(IReadOnlyList<MediaItem> shared)
    {
        var downloads = new StringBuilder();
        if (shared.Count > 0)
        {
            downloads.Append("<h2>Скачать с компьютера</h2><ul>");
            for (var i = 0; i < shared.Count; i++)
                downloads.Append($"<li><a href=\"file/{i}\"><span>{WebUtility.HtmlEncode(shared[i].Name)}</span><small>{shared[i].SizeText}</small></a></li>");
            downloads.Append("</ul>");
        }
        return Template.Replace("{{downloads}}", downloads.ToString());
    }

    private const string Template = """
        <!DOCTYPE html>
        <html lang="ru">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>PhotoMarket</title>
        <style>
        :root { color-scheme: light dark; --line: #8884; --accent: #0067c0; }
        @media (prefers-color-scheme: dark) { :root { --accent: #4cc2ff; } }
        body { font: 17px/1.4 system-ui, sans-serif; max-width: 560px; margin: 0 auto; padding: 24px 20px 48px; }
        h1 { font-size: 26px; margin: 0 0 20px; }
        h2 { font-size: 19px; margin: 36px 0 8px; }
        label { display: block; padding: 18px; border-radius: 10px; background: var(--accent); color: Canvas; text-align: center; font-weight: 600; }
        label:focus-within { outline: 3px solid CanvasText; outline-offset: 2px; }
        input { position: absolute; opacity: 0; width: 1px; height: 1px; }
        ul { list-style: none; margin: 0; padding: 0; }
        li { border-bottom: 1px solid var(--line); padding: 12px 0; }
        li a { display: flex; justify-content: space-between; gap: 16px; color: var(--accent); text-decoration: none; }
        li div { display: flex; justify-content: space-between; gap: 16px; }
        span { overflow-wrap: anywhere; }
        small { white-space: nowrap; opacity: .75; }
        progress { width: 100%; accent-color: var(--accent); }
        </style>
        </head>
        <body>
        <h1>PhotoMarket</h1>
        <label>Отправить на компьютер<input id="files" type="file" multiple accept="image/*,video/*,audio/*"></label>
        <p id="total" role="status"></p>
        <ul id="queue"></ul>
        {{downloads}}
        <script>
        const input = document.getElementById('files'), queue = document.getElementById('queue'), total = document.getElementById('total');
        let chain = Promise.resolve(), done = 0, failed = 0, count = 0;

        function report() {
          total.textContent = `Передано ${done} из ${count}` + (failed ? `, не удалось: ${failed}` : '') +
            (done + failed < count ? '. Не закрывайте страницу.' : '.');
        }

        function send(file, status, bar) {
          return new Promise(resolve => {
            const request = new XMLHttpRequest();
            request.open('PUT', `upload?name=${encodeURIComponent(file.name)}&modified=${file.lastModified}`);
            request.upload.onprogress = e => { bar.value = e.loaded / e.total; };
            request.onload = () => finish(request.status === 200, request.responseText);
            request.onerror = () => finish(false, 'Нет связи с компьютером');
            function finish(ok, text) {
              ok ? done++ : failed++;
              status.textContent = text;
              bar.remove();
              report();
              resolve();
            }
            status.textContent = 'Передаётся';
            request.send(file);
          });
        }

        input.addEventListener('change', () => {
          for (const file of input.files) {
            const row = document.createElement('li'), line = document.createElement('div');
            const name = document.createElement('span'), status = document.createElement('small'), bar = document.createElement('progress');
            name.textContent = file.name;
            status.textContent = 'В очереди';
            bar.value = 0;
            line.append(name, status);
            row.append(line, bar);
            queue.append(row);
            count++;
            chain = chain.then(() => send(file, status, bar));
          }
          report();
          input.value = '';
        });
        </script>
        </body>
        </html>
        """;
}
