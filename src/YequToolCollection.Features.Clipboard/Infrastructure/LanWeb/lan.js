(() => {
"use strict";

const encode = new TextEncoder();
const decode = new TextDecoder();
const magic = encode.encode("TZL1");
const chunkSize = 256 * 1024;
const maxFileSize = 2 * 1024 * 1024 * 1024;
const messages = document.querySelector("#messages");
const statusLine = document.querySelector("#status");
const feedback = document.querySelector("#feedback");
const composer = document.querySelector("#message");
const send = document.querySelector("#send");
const files = document.querySelector("#files");
const upload = document.querySelector("#upload");
const sender = { sender_id: randomId(), sender_name: "Web browser" };
let key, socket, ping, lastId = 0, polling = false;

function randomId() {
    return Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, "0")).join("");
}

function additionalData(kind) {
    return encode.encode("tiez-lan-v1/" + kind);
}

function seal(kind, bytes) {
    const nonce = crypto.getRandomValues(new Uint8Array(12));
    const ciphertext = TiezLanCrypto.gcm(key, nonce, additionalData(kind)).encrypt(bytes);
    const box = new Uint8Array(16 + ciphertext.length);
    box.set(magic);
    box.set(nonce, 4);
    box.set(ciphertext, 16);
    return box;
}

function open(kind, box) {
    if (box.length < 32 || !magic.every((byte, i) => byte === box[i]))
        throw new Error("Invalid encrypted response.");
    return TiezLanCrypto.gcm(key, box.subarray(4, 16), additionalData(kind)).decrypt(box.subarray(16));
}

async function request(path, body) {
    const response = await fetch(path, { method: body ? "POST" : "GET", body, cache: "no-store" });
    if (response.status === 401 || response.status === 403)
        throw new Error("Pairing expired. Scan the current QR code.");
    if (!response.ok)
        throw new Error("Transfer failed (" + response.status + ").");
    return response;
}

function show(message) {
    const item = document.createElement("li");
    const name = document.createElement("strong");
    name.textContent = message.sender_id === sender.sender_id ? "You" : message.sender_name;
    item.append(name);
    const body = document.createElement("p");
    if (message.msg_type === "text") {
        body.textContent = message.content;
    } else if (message.msg_type === "file") {
        const url = new URL(message.content, location.origin);
        if (url.origin !== location.origin || !/^\/download\/[a-f0-9]{32}$/.test(url.pathname))
            return;
        const filename = url.searchParams.get("name") || "file";
        const button = document.createElement("button");
        button.type = "button";
        button.textContent = "Download " + filename;
        button.addEventListener("click", () => download(button, url.pathname, filename));
        body.append(button);
    } else {
        return;
    }
    item.append(body);
    messages.append(item);
    while (messages.children.length > 2048)
        messages.firstElementChild.remove();
    messages.scrollTop = messages.scrollHeight;
}

async function poll() {
    if (polling)
        return;
    polling = true;
    try {
        const response = await request("/s/poll?last_id=" + lastId);
        const page = JSON.parse(decode.decode(open("poll", new Uint8Array(await response.arrayBuffer()))));
        for (const message of page) {
            show(message);
            lastId = message.id;
        }
        statusLine.textContent = "Connected";
    } catch (error) {
        statusLine.textContent = error.message;
    } finally {
        polling = false;
    }
}

function connect() {
    const url = new URL("/ws?s=1", location.origin);
    url.protocol = location.protocol === "https:" ? "wss:" : "ws:";
    socket = new WebSocket(url);
    function sendEvent(event) {
        socket.send(seal("ws", encode.encode(JSON.stringify(event))));
    }
    socket.addEventListener("open", () => {
        sendEvent({ type: "identity", device_id: sender.sender_id, device_name: sender.sender_name });
        ping = setInterval(() => sendEvent({ type: "ping" }), 30000);
        void poll();
    });
    socket.addEventListener("message", () => void poll());
    socket.addEventListener("close", () => {
        clearInterval(ping);
        setTimeout(connect, 4000);
    });
}

document.querySelector("#chat").addEventListener("submit", async event => {
    event.preventDefault();
    if (!key || !composer.value.trim())
        return;
    const bytes = encode.encode(JSON.stringify({ ...sender, content: composer.value }));
    send.disabled = true;
    composer.readOnly = true;
    try {
        await request("/s/send-text", seal("text", bytes));
        composer.value = "";
        feedback.textContent = "";
        await poll();
    } catch (error) {
        feedback.textContent = error.message;
    } finally {
        send.disabled = false;
        composer.readOnly = false;
    }
});

document.querySelector("#transfer").addEventListener("submit", async event => {
    event.preventDefault();
    const selected = Array.from(files.files);
    const size = selected.reduce((total, file) => total + file.size, 0);
    if (!key || selected.length === 0)
        return;
    if (size > maxFileSize || selected.length > 1000) {
        feedback.textContent = "Choose up to 1,000 files totaling at most 2 GiB.";
        return;
    }
    upload.disabled = files.disabled = true;
    try {
        const batch = selected.length > 1 ? randomId() : null;
        for (const [index, file] of selected.entries()) {
            const id = randomId();
            const count = Math.max(1, Math.ceil(file.size / chunkSize));
            for (let part = 0; part < count; part++) {
                feedback.textContent = "Sending " + file.name + " (" + (part + 1) + "/" + count + ")…";
                const meta = encode.encode(JSON.stringify({
                    ...sender, upload_id: id, chunk_index: part, total_chunks: count,
                    file_name: file.name, total_size: file.size,
                    batch_id: batch, batch_name: batch ? "Browser files" : null,
                    batch_index: batch ? index : null, batch_total: batch ? selected.length : null,
                    batch_size: batch ? size : null
                }));
                const bytes = new Uint8Array(await file.slice(part * chunkSize, (part + 1) * chunkSize).arrayBuffer());
                const body = new Uint8Array(4 + meta.length + bytes.length);
                new DataView(body.buffer).setUint32(0, meta.length);
                body.set(meta, 4);
                body.set(bytes, 4 + meta.length);
                await request("/s/upload-chunk", seal("upload", body));
            }
        }
        files.value = "";
        feedback.textContent = "Files sent.";
        await poll();
    } catch (error) {
        feedback.textContent = error.message;
    } finally {
        upload.disabled = files.disabled = false;
    }
});

async function download(button, path, filename) {
    button.disabled = true;
    feedback.textContent = "Receiving " + filename + "…";
    try {
        const response = await request("/s" + path);
        const length = Number(response.headers.get("Content-Length"));
        const reader = response.body.getReader();
        let buffer = new Uint8Array(), consumed = 0, part = 0;
        const parts = [];
        try {
            for (;;) {
                const { done, value } = await reader.read();
                if (done)
                    break;
                const bytes = new Uint8Array(buffer.length + value.length);
                bytes.set(buffer);
                bytes.set(value, buffer.length);
                let offset = 0;
                while (bytes.length - offset >= 4) {
                    const frame = new DataView(bytes.buffer).getUint32(offset);
                    if (frame < 32 || frame > chunkSize + 32)
                        throw new Error("Invalid encrypted file.");
                    if (bytes.length - offset < frame + 4)
                        break;
                    consumed += frame + 4;
                    parts.push(open("download/" + part++ + "/" + Number(consumed === length),
                        bytes.subarray(offset + 4, offset + 4 + frame)));
                    offset += frame + 4;
                }
                buffer = bytes.slice(offset);
            }
            if (part === 0 || consumed !== length || buffer.length)
                throw new Error("Incomplete file download.");
        } finally {
            await reader.cancel();
        }
        const url = URL.createObjectURL(new Blob(parts, { type: "application/octet-stream" }));
        const link = document.createElement("a");
        link.href = url;
        link.download = filename;
        document.body.append(link);
        link.click();
        link.remove();
        setTimeout(() => URL.revokeObjectURL(url), 30000);
        feedback.textContent = "File received.";
    } catch (error) {
        feedback.textContent = error.message;
    } finally {
        button.disabled = false;
    }
}

try {
    const fragment = new URLSearchParams(location.hash.slice(1));
    let secret = fragment.get("k");
    if (secret)
        sessionStorage.setItem("clipboardplus.lan.key", secret);
    else
        secret = sessionStorage.getItem("clipboardplus.lan.key");
    history.replaceState(null, "", "/");
    if (!secret || !/^[A-Za-z0-9_-]{43}$/.test(secret))
        throw new Error("Scan the pairing QR code to connect.");
    key = Uint8Array.from(atob(secret.replace(/-/g, "+").replace(/_/g, "/") + "="), ch => ch.charCodeAt(0));
    composer.disabled = send.disabled = files.disabled = upload.disabled = false;
    void poll();
    setInterval(poll, 2000);
    connect();
} catch (error) {
    statusLine.textContent = error.message;
}
})();
