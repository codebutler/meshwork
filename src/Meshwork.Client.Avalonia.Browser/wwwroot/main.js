import { dotnet } from './_framework/dotnet.js';

const peers = new Map();
let exportsRef = null;

function wireDataChannel(peerId, dc) {
    dc.binaryType = 'arraybuffer';
    let openNotified = false;
    const notifyOpen = () => {
        if (openNotified) return;
        openNotified = true;
        exportsRef?.Meshwork?.Client?.Avalonia?.Browser?.BrowserWebRtcAdapter?.OnDataChannelOpened(peerId);
    };
    dc.onopen = notifyOpen;
    dc.onclose = () => exportsRef?.Meshwork?.Client?.Avalonia?.Browser?.BrowserWebRtcAdapter?.OnDataChannelClosed(peerId, 'channel-closed');
    dc.onerror = (ev) => exportsRef?.Meshwork?.Client?.Avalonia?.Browser?.BrowserWebRtcAdapter?.OnDataChannelClosed(peerId, ev?.message || 'channel-error');
    dc.onmessage = (ev) => {
        if (ev.data instanceof ArrayBuffer) {
            const bytes = new Uint8Array(ev.data);
            exportsRef?.Meshwork?.Client?.Avalonia?.Browser?.BrowserWebRtcAdapter?.OnDataReceived(peerId, bytes);
        }
    };
    const entry = peers.get(peerId);
    if (entry) {
        entry.dc = dc;
    }
    if (dc.readyState === 'open') {
        notifyOpen();
    }
}

const meshworkWebRtc = {
    createPeer(peerId, isOfferer, iceServersJson) {
        const iceUrls = JSON.parse(iceServersJson || '[]');
        const iceServers = iceUrls.map(urls => ({ urls }));
        const pc = new RTCPeerConnection({ iceServers });
        const entry = { pc, dc: null, remoteDescriptionSet: false, pendingCandidates: [] };
        peers.set(peerId, entry);

        pc.onicecandidate = (ev) => {
            if (ev.candidate) {
                exportsRef?.Meshwork?.Client?.Avalonia?.Browser?.BrowserWebRtcAdapter?.OnLocalIceCandidate(
                    peerId,
                    ev.candidate.candidate || '',
                    ev.candidate.sdpMid || '',
                    ev.candidate.sdpMLineIndex ?? -1
                );
            }
        };

        pc.onconnectionstatechange = () => {
            // Only treat 'failed' and 'closed' as terminal; 'disconnected' can be transient during ICE restart.
            if (pc.connectionState === 'failed' || pc.connectionState === 'closed') {
                exportsRef?.Meshwork?.Client?.Avalonia?.Browser?.BrowserWebRtcAdapter?.OnDataChannelClosed(peerId, pc.connectionState);
            }
        };

        if (isOfferer) {
            const dc = pc.createDataChannel('meshwork', { ordered: true });
            wireDataChannel(peerId, dc);
        } else {
            pc.ondatachannel = (ev) => wireDataChannel(peerId, ev.channel);
        }
    },

    async flushPendingCandidates(entry) {
        if (!entry || !entry.remoteDescriptionSet || entry.pendingCandidates.length === 0) return;
        const queued = entry.pendingCandidates.splice(0, entry.pendingCandidates.length);
        for (const candidate of queued) {
            try {
                await entry.pc.addIceCandidate(candidate);
            } catch {
                // Ignore late/invalid queued candidates
            }
        }
    },

    async createOffer(peerId) {
        const entry = peers.get(peerId);
        if (!entry) throw new Error('Peer not found: ' + peerId);
        const offer = await entry.pc.createOffer();
        await entry.pc.setLocalDescription(offer);
        return offer.sdp || '';
    },

    async createAnswer(peerId, remoteOfferSdp) {
        const entry = peers.get(peerId);
        if (!entry) throw new Error('Peer not found: ' + peerId);
        await entry.pc.setRemoteDescription({ type: 'offer', sdp: remoteOfferSdp });
        entry.remoteDescriptionSet = true;
        await this.flushPendingCandidates(entry);
        const answer = await entry.pc.createAnswer();
        await entry.pc.setLocalDescription(answer);
        return answer.sdp || '';
    },

    async setRemoteAnswer(peerId, remoteAnswerSdp) {
        const entry = peers.get(peerId);
        if (!entry) throw new Error('Peer not found: ' + peerId);
        await entry.pc.setRemoteDescription({ type: 'answer', sdp: remoteAnswerSdp });
        entry.remoteDescriptionSet = true;
        await this.flushPendingCandidates(entry);
    },

    async addIceCandidate(peerId, candidate, sdpMid, sdpMLineIndex) {
        const entry = peers.get(peerId);
        if (!entry || !candidate) return;
        let normalized = candidate.trim();
        if (normalized.startsWith('a=')) normalized = normalized.slice(2);
        if (normalized && !normalized.startsWith('candidate:')) normalized = 'candidate:' + normalized;
        const hasMid = !!sdpMid;
        const hasIndex = sdpMLineIndex >= 0;
        const init = {
            candidate: normalized,
            sdpMid: hasMid ? sdpMid : (hasIndex ? null : '0'),
            sdpMLineIndex: hasIndex ? sdpMLineIndex : (hasMid ? null : 0)
        };
        if (!entry.remoteDescriptionSet) {
            entry.pendingCandidates.push(init);
            return;
        }
        try {
            await entry.pc.addIceCandidate(init);
        } catch (err) {
            console.warn('[meshworkWebRtc] addIceCandidate ignored:', init.candidate, err?.message || err);
        }
    },

    sendData(peerId, data) {
        const entry = peers.get(peerId);
        if (!entry?.dc || entry.dc.readyState !== 'open') {
            throw new Error('DataChannel is not open for peer: ' + peerId);
        }
        entry.dc.send(data);
    },

    closePeer(peerId) {
        const entry = peers.get(peerId);
        if (entry) {
            try { entry.dc?.close(); } catch { }
            try { entry.pc?.close(); } catch { }
            peers.delete(peerId);
        }
    }
};

const meshworkStorage = {
    getItem(key) {
        try {
            return window.localStorage.getItem(key);
        } catch {
            return null;
        }
    },
    setItem(key, value) {
        try {
            window.localStorage.setItem(key, value);
        } catch {
            // Ignore storage quota / private-mode restrictions
        }
    }
};

const isBrowser = typeof window !== 'undefined';
if (isBrowser) {
    const dotnetRuntime = await dotnet
        .withDiagnosticTracing(false)
        .withApplicationArgumentsFromQuery()
        .create();

    dotnetRuntime.setModuleImports('main.js', { meshworkWebRtc, meshworkStorage });
    const config = dotnetRuntime.getConfig();
    exportsRef = await dotnetRuntime.getAssemblyExports(config.mainAssemblyName);
    await dotnetRuntime.runMain(config.mainAssemblyName, [globalThis.location.href]);
}
