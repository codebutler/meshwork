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
        const entry = { pc, dc: null };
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
            if (pc.connectionState === 'failed' || pc.connectionState === 'closed' || pc.connectionState === 'disconnected') {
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
        const answer = await entry.pc.createAnswer();
        await entry.pc.setLocalDescription(answer);
        return answer.sdp || '';
    },

    async setRemoteAnswer(peerId, remoteAnswerSdp) {
        const entry = peers.get(peerId);
        if (!entry) throw new Error('Peer not found: ' + peerId);
        await entry.pc.setRemoteDescription({ type: 'answer', sdp: remoteAnswerSdp });
    },

    async addIceCandidate(peerId, candidate, sdpMid, sdpMLineIndex) {
        const entry = peers.get(peerId);
        if (!entry || !candidate) return;
        await entry.pc.addIceCandidate({
            candidate,
            sdpMid: sdpMid || null,
            sdpMLineIndex: sdpMLineIndex >= 0 ? sdpMLineIndex : null
        });
    },

    sendData(peerId, data) {
        const entry = peers.get(peerId);
        if (entry?.dc && entry.dc.readyState === 'open') {
            entry.dc.send(data);
        }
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
