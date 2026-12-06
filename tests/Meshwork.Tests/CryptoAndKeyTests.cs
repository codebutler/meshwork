using System;
using System.Security.Cryptography;
using System.Text;
using Meshwork.Backend.Core;
using Meshwork.Backend.Core.Transport;
using Xunit;

namespace Meshwork.Tests;

public class CryptoAndKeyTests
{
    [Fact]
    public void Ed25519IdentitySignVerifyAndTamperDetection()
    {
        var identity = CryptoIdentity.Generate();
        Assert.True(CryptoIdentity.IsValidNodeId(identity.NodeId));

        var roundTripped = CryptoIdentity.FromPrivateKeyBase64(identity.ExportPrivateKeyBase64());
        Assert.Equal(identity.NodeId, roundTripped.NodeId);

        var payload = Encoding.UTF8.GetBytes("Meshwork Ed25519 signature check");
        var signature = identity.Sign(payload);
        Assert.Equal(CryptoIdentity.SignatureSize, signature.Length);
        Assert.True(CryptoIdentity.Verify(identity.NodeId, payload, signature));

        var tampered = (byte[])payload.Clone();
        tampered[0] ^= 0xFF;
        Assert.False(CryptoIdentity.Verify(identity.NodeId, tampered, signature));
    }

    [Fact]
    public void X25519HkdfAndChaCha20Poly1305EndToEnd()
    {
        var aliceIdentity = CryptoIdentity.Generate();
        var bobIdentity = CryptoIdentity.Generate();

        var aliceEphemeral = CryptoIdentity.GenerateEphemeralKeyPair();
        var bobEphemeral = CryptoIdentity.GenerateEphemeralKeyPair();

        var aliceSecret = CryptoIdentity.ComputeX25519SharedSecret(
            aliceEphemeral,
            bobEphemeral.GeneratePublicKey().GetEncoded());
        var bobSecret = CryptoIdentity.ComputeX25519SharedSecret(
            bobEphemeral,
            aliceEphemeral.GeneratePublicKey().GetEncoded());

        Assert.Equal(aliceSecret, bobSecret);

        var salt = Encoding.UTF8.GetBytes($"{aliceIdentity.NodeId}|{bobIdentity.NodeId}");
        var info = Encoding.UTF8.GetBytes("Meshwork-Test-HKDF");
        var aliceKey = CryptoIdentity.DeriveKeyHkdf(aliceSecret, salt, info, CryptoIdentity.SymmetricKeySize);
        var bobKey = CryptoIdentity.DeriveKeyHkdf(bobSecret, salt, info, CryptoIdentity.SymmetricKeySize);
        Assert.Equal(aliceKey, bobKey);

        var nonce = RandomNumberGenerator.GetBytes(CryptoIdentity.NonceSize);
        var aad = Encoding.UTF8.GetBytes("header-aad");
        var plaintext = Encoding.UTF8.GetBytes("Top secret mesh message");

        var ciphertext = CryptoIdentity.EncryptChaChaPoly(aliceKey, nonce, plaintext, aad);
        var decrypted = CryptoIdentity.DecryptChaChaPoly(bobKey, nonce, ciphertext, aad);
        Assert.Equal(plaintext, decrypted);

        var badCipher = (byte[])ciphertext.Clone();
        badCipher[^1] ^= 0x01;
        Assert.Throws<UnableToDecryptException>(() =>
            CryptoIdentity.DecryptChaChaPoly(bobKey, nonce, badCipher, aad));
    }

    [Fact]
    public void TransportEncryptorDerivesSymmetricSessionAndUniquePerFrameNonces()
    {
        var encA = new AESTransportEncryptor(isResponder: false);
        var encB = new AESTransportEncryptor(isResponder: true);

        var pubA = encA.CreateKeyExchange();
        var pubB = encB.CreateKeyExchange();

        encA.CompleteKeyExchange(pubB);
        encB.CompleteKeyExchange(pubA);

        Assert.Equal(encA.TranscriptHash, encB.TranscriptHash);

        var msg1 = Encoding.UTF8.GetBytes("Frame payload 1");
        var cipher1 = encA.Encrypt(msg1);
        var cipher2 = encA.Encrypt(msg1);

        Assert.NotEqual(cipher1, cipher2); // Unique counter nonce per frame
        Assert.Equal(msg1, encB.Decrypt(cipher1));
        Assert.Equal(msg1, encB.Decrypt(cipher2));

        // Replay must be rejected
        Assert.Throws<UnableToDecryptException>(() => encB.Decrypt(cipher1));

        // Reflection back to sender must be rejected (directional keys)
        Assert.Throws<UnableToDecryptException>(() => encA.Decrypt(cipher1));

        var reply = Encoding.UTF8.GetBytes("Reverse frame");
        var replyCipher = encB.Encrypt(reply);
        Assert.Equal(reply, encA.Decrypt(replyCipher));
    }

    [Fact]
    public void PasswordEncryptDecryptUsesPbkdf2AndChaChaPoly()
    {
        var salt = Encoding.UTF8.GetBytes("test-network-salt");
        const string password = "hunter2-modern-meshwork";
        const string secret = "Sensitive chat room payload";

        var sealedText = Encryption.PasswordEncrypt(password, secret, salt);
        Assert.NotEqual(secret, sealedText);

        var opened = Encryption.PasswordDecrypt(password, sealedText, salt);
        Assert.Equal(secret, opened);

        Assert.ThrowsAny<Exception>(() =>
            Encryption.PasswordDecrypt("wrong-password", sealedText, salt));
    }

    [Fact]
    public void PublicKeyInviteUriAndArmoredRoundTrip()
    {
        var identity = CryptoIdentity.Generate();
        var pub = new PublicKey("Alice", identity.NodeId);

        var uri = pub.ToInviteUri("MeshworkMain", "127.0.0.1:7332");
        Assert.StartsWith("meshwork://invite/", uri);

        var parsedFromUri = PublicKey.ParseInviteOrArmored(uri);
        Assert.Equal("Alice", parsedFromUri.Nickname);
        Assert.Equal(identity.NodeId, parsedFromUri.Fingerprint);
        Assert.Equal("MeshworkMain", parsedFromUri.NetworkName);
        Assert.Equal("127.0.0.1:7332", parsedFromUri.EndpointHint);

        var armored = pub.ToArmoredString();
        var parsedFromArmor = PublicKey.ParseInviteOrArmored(armored);
        Assert.Equal("Alice", parsedFromArmor.Nickname);
        Assert.Equal(identity.NodeId, parsedFromArmor.Fingerprint);
    }
}
