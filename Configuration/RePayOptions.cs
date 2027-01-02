namespace RePay.WhatsAppPoc.Services;

public sealed class RePayOptions
{
    public const string SectionName = "RePay";

    // Product addresses remain stable while the underlying host changes.
    public string PublicApiBaseUrl { get; init; } = "https://api.repay.sa";
    // Service review is hosted by the gateway. Override with a verified custom domain.
    public string ServiceReviewBaseUrl { get; init; } = "https://repay-whatsapp-gateway-xtnyng.tarout.app";
    public bool WalletAuthEnabled { get; init; }
    // Off by default; even true requires a registered, ready whole-account erasure coordinator.
    public bool WalletAccountDeletionEnabled { get; init; }
    // Set only when the exact, approved privacy and terms PDFs are published.
    public string WalletLegalVersion { get; init; } = "";
    public bool WalletTestCardsEnabled { get; init; }
    // Opt-in search suggestions only. No agent access or payment authorization.
    public bool WalletSubscriptionSearchEnabled { get; init; }
    public string WalletSubscriptionSearchApiKey { get; init; } = "";
    // Opt-in synthetic-only storage bridge. Independent key, environment only.
    public bool WalletVaultSandboxEnabled { get; init; }
    public string WalletVaultSandboxBridgeKey { get; init; } = "";
    // Server-side encrypted card vault on the existing Tarout database.
    // Off unless explicitly enabled. CVV is never stored. The wrapping key
    // is secret-only and must not be placed in appsettings.
    public bool WalletCardVaultEnabled { get; init; }
    public string WalletCardVaultKey { get; init; } = "";
    public bool WalletMcpEnabled { get; init; }
    public string WalletMcpSandboxToken { get; init; } = "";
    // Public OAuth issuer for consumer MCP clients. MCP resource is {issuer}/mcp.
    public string WalletOAuthIssuer { get; init; } = "https://repay-whatsapp-gateway-xtnyng.tarout.app";
    // Test-only: allow HTTP loopback checkout URLs for the local filler.
    public bool WalletCheckoutAllowLoopback { get; init; }
    // Verified, explicitly reviewed checkout hosts. Empty means no live checkout.
    // A host entry is not a PCI certification or merchant authorization.
    public string[] WalletPaymentCheckoutHosts { get; init; } = [];
    // Independently verified issuer ACS HTTPS hosts; never learned from an agent
    // or from an arbitrary frame/redirect on a merchant's page.
    public string[] WalletBankChallengeHosts { get; init; } = [];
    // REST and first-party browser preparation are opt-in until reviewed.
    public bool WalletDirectPaymentsEnabled { get; init; }
    // Product search fallback. A real provider uses WalletProductSearchApiKey.
    // Without a key, search reads configured Saudi store search pages only.
    public string WalletProductSearchProvider { get; init; } = "stores";
    public string WalletProductSearchApiKey { get; init; } = "";
    public string WalletProductSearchStores { get; init; } = "";
    // Shipping and VAT may exceed the approved product price by this many halalas.
    public long WalletCheckoutOverageCapMinor { get; init; } = 7500;
    // WebAuthn relying party for wallet passkeys. Origins are comma-separated.
    public string WalletWebAuthnRpId { get; init; } = "wallet.repay.sa";
    public string WalletWebAuthnOrigins { get; init; } = "https://wallet.repay.sa";
    // When true, vault approve requires a verified passkey assertion. Deny never does.
    public bool WalletApprovalWebAuthnRequired { get; init; } = true;
    // Wallet verification is independent of the WhatsApp conversation transport.
    public string WalletOtpProvider { get; init; } = "disabled";
    public string WalletBevatelApiKey { get; init; } = "";
    public string WalletBevatelSenderId { get; init; } = "";
    // Separate opt-in email OTP setup (Resend). Independent of the SMS
    // provider above: enabling it never changes Bevatel/Meta delivery.
    public bool WalletEmailOtpEnabled { get; init; }
    public string WalletResendApiKey { get; init; } = "";
    public string WalletEmailFrom { get; init; } = "RePay <no-reply@repay.sa>";
    public string WalletOtpTemplateName { get; init; } = "";
    public string WalletOtpTemplateLanguage { get; init; } = "ar";
    // Opt-in read/profile pilot for GitHub Pages. No cross-site cookies or payment execution.
    public bool WalletSplitFrontendEnabled { get; init; }
    public string WalletSplitApiBaseUrl { get; init; } = "https://repay-whatsapp-gateway-xtnyng.tarout.app";
    // Transitional masked POC legacy endpoint, automatically refused whenever WalletAuthEnabled is true.
    public bool LegacyTransferPreviewEnabled { get; init; } = true;
    // No browser-accessible payment execution. Approval records can be exercised only in test/internal code.
    public bool WalletApprovalReadEnabled { get; init; }
    public string McpBaseUrl { get; init; } = "https://mcp.repay.sa";
    public string WalletBaseUrl { get; init; } = "https://wallet.repay.sa";
    public string[] WalletOrigins { get; init; } = ["https://wallet.repay.sa"];

    // Endpoints are configuration. Keys are environment-only and never belong
    // in source code, appsettings.json, logs, or client bundles.
    public string MetaGraphBaseUrl { get; init; } = "https://graph.facebook.com";
    public string GroqBaseUrl { get; init; } = "https://api.groq.com/openai/v1";
    public string GeminiBaseUrl { get; init; } = "https://generativelanguage.googleapis.com/v1beta";
    public string AnalyticsPhone { get; init; } = "";
    public string AnalyticsPassword { get; init; } = "";
    // Separate dashboard authentication from the historical avatar lookup key.
    public string AnalyticsAvatarKey { get; init; } = "";
    public string DatabaseConnectionString { get; init; } = "";
    public string DatabaseSchema { get; init; } = "";
    public bool RequireDurableDatabase { get; init; }
    public string DataDirectory { get; init; } = "App_Data";
    public string WhatsAppVerifyToken { get; init; } = "";
    public string MetaAppSecret { get; init; } = "";
    public string MetaAccessToken { get; init; } = "";
    public string MetaPhoneNumberId { get; init; } = "";
    public string MetaGraphApiVersion { get; init; } = "v25.0";
    // Kept for source compatibility with the original POC client. The active
    // agent router uses Groq first and Gemini as its fallback.
    public string OpenAiApiKey { get; init; } = "";
    public string OpenAiModel { get; init; } = "gpt-4.1-mini";
    public string GroqApiKey { get; init; } = "";
    public string GroqModel { get; init; } = "qwen/qwen3.8-27b";
    public string GeminiApiKey { get; init; } = "";
    public string GeminiModel { get; init; } = "gemini-2.5-flash";
    // The WhatsApp channel never owns the agent instructions or model. It only
    // sends a message to this RePay-controlled, server-to-server boundary.
    public string AgentCoreBaseUrl { get; init; } = "";
    public string AgentChannelToken { get; init; } = "";
    // Keep the WhatsApp transport independent from the chosen agent runtime.
    public string AgentChannelPath { get; init; } = "/api/agent-channel/messages";
    public string BrowserAgentBaseUrl { get; init; } = "";

    // Ownership is explicit so storage can move without changing workflows.
    // Tarout keeps AI state; Google Cloud will become the system of record for
    // customers and financial data. These values are descriptive for now;
    // provider selection remains in dependency registration.
    public string AiDataOwner { get; init; } = "Tarout";
    public string CustomerDataOwner { get; init; } = "Tarout";
}

