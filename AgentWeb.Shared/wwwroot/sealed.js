// Cifra un valore per il computer di un agente daemon: JWE compatto ECDH-ES + A256GCM (RFC 7516/7518), con Web Crypto.
// Il testo in chiaro non lascia mai il browser (o la WebView dell'app): al server arriva solo il risultato di questa funzione.
// Stesso formato che il daemon apre con Jwe.Open (AgentWeb.Cli/DaemonSecrets.cs).
const enc = new TextEncoder();

function b64url(bytes) {
    let s = "";
    for (const b of new Uint8Array(bytes)) s += String.fromCharCode(b);
    return btoa(s).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

function u32(n) { return new Uint8Array([(n >>> 24) & 255, (n >>> 16) & 255, (n >>> 8) & 255, n & 255]); }

function concat(...parts) {
    const out = new Uint8Array(parts.reduce((n, p) => n + p.length, 0));
    let i = 0;
    for (const p of parts) { out.set(p, i); i += p.length; }
    return out;
}

// x, y: chiave pubblica P-256 del computer (base64url); plaintext: il valore inserito dalla persona.
export async function sealEcdhEsA256Gcm(x, y, plaintext) {
    const subtle = globalThis.crypto.subtle;
    const peer = await subtle.importKey("jwk", { kty: "EC", crv: "P-256", x, y, ext: true }, { name: "ECDH", namedCurve: "P-256" }, false, []);
    const eph = await subtle.generateKey({ name: "ECDH", namedCurve: "P-256" }, true, ["deriveBits"]);
    const epk = await subtle.exportKey("jwk", eph.publicKey);
    const z = new Uint8Array(await subtle.deriveBits({ name: "ECDH", public: peer }, eph.privateKey, 256));

    // Concat KDF (RFC 7518 §4.6): AlgorithmID "A256GCM", PartyUInfo e PartyVInfo vuoti, 256 bit.
    const alg = enc.encode("A256GCM");
    const cekBytes = await subtle.digest("SHA-256", concat(u32(1), z, u32(alg.length), alg, u32(0), u32(0), u32(256)));
    const cek = await subtle.importKey("raw", cekBytes, { name: "AES-GCM" }, false, ["encrypt"]);

    const header = b64url(enc.encode(JSON.stringify({ alg: "ECDH-ES", enc: "A256GCM", epk: { kty: "EC", crv: "P-256", x: epk.x, y: epk.y } })));
    const iv = globalThis.crypto.getRandomValues(new Uint8Array(12));
    const sealed = new Uint8Array(await subtle.encrypt({ name: "AES-GCM", iv, additionalData: enc.encode(header), tagLength: 128 }, cek, enc.encode(plaintext)));
    const ct = sealed.slice(0, sealed.length - 16), tag = sealed.slice(sealed.length - 16);
    return `${header}..${b64url(iv)}.${b64url(ct)}.${b64url(tag)}`;
}
