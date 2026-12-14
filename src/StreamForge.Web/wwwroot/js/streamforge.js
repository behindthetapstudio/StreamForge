// StreamForge browser helpers: direct-to-Blob upload, HLS playback, live chat.
window.sf = {
  hasFile(id) { const f = document.getElementById(id); return !!(f && f.files && f.files.length); },

  // Episode 2: PUT the file straight to Blob Storage using the SAS URL from our API.
  upload(id, sasUrl, dotnet) {
    const file = document.getElementById(id).files[0];
    return new Promise(resolve => {
      const xhr = new XMLHttpRequest();
      xhr.open('PUT', sasUrl);
      xhr.setRequestHeader('x-ms-blob-type', 'BlockBlob');       // one request, up to 5,000 MiB
      xhr.setRequestHeader('x-ms-version', '2023-11-03');
      xhr.setRequestHeader('Content-Type', file.type || 'video/mp4');
      let last = -1;
      xhr.upload.onprogress = e => {
        if (!e.lengthComputable) return;
        const p = Math.floor(e.loaded * 100 / e.total);
        if (p !== last) { last = p; dotnet.invokeMethodAsync('Progress', p); }
      };
      xhr.onload = () => resolve(xhr.status >= 200 && xhr.status < 300);
      xhr.onerror = () => resolve(false);
      xhr.send(file);
    });
  },

  // Episode 6: adaptive streaming. hls.js picks 360p or 720p as your bandwidth changes.
  play(id, url, live) {
    const video = document.getElementById(id);
    if (!video) return;
    if (window.Hls && Hls.isSupported()) {   // hls.js first: same behaviour in every desktop browser
      const hls = new Hls(live ? { liveSyncDurationCount: 2 } : {});
      hls.loadSource(url);
      hls.attachMedia(video);
      if (live) hls.on(Hls.Events.ERROR, (_, d) => { if (d.fatal) setTimeout(() => hls.loadSource(url), 3000); });
      return;
    }
    if (video.canPlayType('application/vnd.apple.mpegurl')) video.src = url;   // iPhone Safari: native HLS
  },

  // Episode 13: chat over Azure Web PubSub (json.webpubsub.azure.v1 subprotocol).
  chat: null,
  chatConnect(url, group, name) {
    if (url.startsWith('/')) url = (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + url;   // local relay
    const ws = new WebSocket(url, 'json.webpubsub.azure.v1');
    sf.chat = { ws, group, name, ack: 1 };
    ws.onopen = () => ws.send(JSON.stringify({ type: 'joinGroup', group, ackId: sf.chat.ack++ }));
    ws.onmessage = e => {
      const m = JSON.parse(e.data);
      if (m.type === 'message' && m.from === 'group' && m.data) sf.chatShow(m.data.name, m.data.text);
    };
    ws.onclose = () => sf.chatShow('StreamForge', 'Chat disconnected. Refresh to rejoin.');
  },
  chatSend(e) {
    e.preventDefault();
    const input = document.getElementById('chatinput');
    const text = input.value.trim();
    if (!text || !sf.chat || sf.chat.ws.readyState !== 1) return;
    sf.chat.ws.send(JSON.stringify({ type: 'sendToGroup', group: sf.chat.group, dataType: 'json',
      data: { name: sf.chat.name, text }, ackId: sf.chat.ack++ }));
    input.value = '';
  },
  chatShow(name, text) {
    const log = document.getElementById('chatlog');
    if (!log) return;
    const row = document.createElement('div');
    row.className = 'msg';
    const b = document.createElement('b'); b.textContent = name + ' ';
    const t = document.createElement('span'); t.textContent = text;
    row.append(b, t);
    log.append(row);
    log.scrollTop = log.scrollHeight;
  }
};
