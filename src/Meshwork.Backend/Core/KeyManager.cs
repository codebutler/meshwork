using System;

namespace Meshwork.Backend.Core
{
    public class KeyManager
    {
        private readonly ISettings settings;

        public KeyManager(ISettings settings)
        {
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            Identity = LoadOrCreateIdentity();
        }

        public CryptoIdentity Identity { get; private set; }

        public string NodeId => Identity.NodeId;

        private CryptoIdentity LoadOrCreateIdentity()
        {
            var raw = settings.PrivateKey;
            if (!string.IsNullOrWhiteSpace(raw) && !raw.TrimStart().StartsWith("<", StringComparison.Ordinal)) {
                try {
                    return CryptoIdentity.FromPrivateKeyBase64(raw);
                } catch (Exception ex) {
                    LoggingService.LogWarning("Existing private key was invalid ({0}); generating a new Ed25519 identity.", ex.Message);
                }
            }

            var generated = CryptoIdentity.Generate();
            settings.PrivateKey = generated.ExportPrivateKeyBase64();
            try {
                settings.SaveSettings();
            } catch (Exception ex) {
                LoggingService.LogWarning("Could not immediately persist newly generated private key: {0}", ex.Message);
            }
            return generated;
        }

        public CryptoIdentity RegenerateIdentity()
        {
            Identity = CryptoIdentity.Generate();
            settings.PrivateKey = Identity.ExportPrivateKeyBase64();
            return Identity;
        }
    }
}
