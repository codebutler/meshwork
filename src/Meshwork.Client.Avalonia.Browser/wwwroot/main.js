import { dotnet } from './_framework/dotnet.js';

const peers = new Map();
let exportsRef = null;

function wireDataChannel(peerId, dc) {
    dc.binaryType = 'arraybuffer';
    dc.onopen = () => exportsRef?.Meshwork?.Client?.Avalonia?.Browser?.BrowserWebRtcAdapter?.OnDataChannelOpened(peerId);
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
        const init = {
            candidate,
            sdpMid: sdpMid || null,
            sdpMLineIndex: sdpMLineIndex >= 0 ? sdpMLineIndex : null
        };
        if (!entry.remoteDescriptionSet) {
            entry.pendingCandidates.push(init);
            return;
        }
        await entry.pc.addIceCandidate(init);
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

const isBrowser = typeof window !== 'undefined';
if (isBrowser) {
    const { setModuleImports, getAssemblyExports, getConfig, runMain } = await dotnet
        .withDiagnosticTracing(false)
        .create();

    setModuleImports('main.js', { meshworkWebRtc });
    const config = getConfig();
    exportsRef = await getAssemblyExports(config.mainAssemblyName);
    await runMain(config.mainAssemblyName, []);
}
