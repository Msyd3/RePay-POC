using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static partial class WalletMcpEndpoints
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static void MapWalletMcp(this WebApplication app)
    {
        app.MapGet("/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed)).RequireCors("oauth-public");
        app.MapPost("/mcp", HandleAsync).RequireCors("oauth-public").RequireRateLimiting("wallet-auth");
        MapDirectPaymentApi(app);
    }

    private static async Task<IResult> HandleAsync(HttpContext ctx, IOptions<RePayOptions> options, ConversationStore db, CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.ContentType = "application/json";
        var cfg = options.Value;
        if (!cfg.WalletMcpEnabled || !cfg.WalletCardVaultEnabled || !cfg.WalletAuthEnabled || !db.HasDurableWebhookInbox)
            return Results.NotFound();
        var grant = ctx.Request.Headers["X-RePay-Agent-Grant"].ToString();
        string ownerId;
        string? agentName;
        var agentVerified = false;
        string? agentKey = null;
        var legacy = AuthorizedAgent(ctx, cfg);
        if (legacy)
        {
            var grantInfo = await db.ReadWalletAgentGrantInfoAsync(grant, DateTimeOffset.UtcNow, ct);
            if (grantInfo is null) return UnauthorizedMcp(ctx, cfg);
            ownerId = grantInfo.Value.UserId;
            agentName = AgentName(grantInfo.Value.ClientName, grantInfo.Value.Label);
        }
        else
        {
            var bearer = Bearer(ctx);
            var access = bearer is null ? null : await db.ReadWalletOAuthAccessAsync(bearer, DateTimeOffset.UtcNow, ct, WalletOAuthEndpoints.Issuer(cfg) + "/mcp");
            if (access is null) return UnauthorizedMcp(ctx, cfg);
            ownerId = access.UserId;
            agentName = access.ClientName;
            agentVerified = access.Verified;
            agentKey = access.AgentKey;
        }

        JsonDocument doc;
        try { doc = await JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken: ct); }
        catch (JsonException) { return RpcError(null, -32700, "parse_error"); }
        using (doc)
        {
            var root = doc.RootElement;
            var id = root.TryGetProperty("id", out var idEl) ? idEl.Clone() : (JsonElement?)null;
            var method = root.TryGetProperty("method", out var methodEl) ? methodEl.GetString() : null;
            if (method is "initialize")
            {
                var clientName = ReadClientName(root);
                if (legacy && clientName is not null) await db.SetWalletAgentGrantClientAsync(grant, clientName, ct);
                return RpcOk(id, new
                {
                    protocolVersion = NegotiatedVersion(root),
                    capabilities = new
                    {
                        tools = new { },
                        resources = new { },
                        extensions = new Dictionary<string, object?>
                        {
                            ["io.modelcontextprotocol/ui"] = new { mimeTypes = new[] { WalletMcpUi.MimeType } }
                        }
                    },
                    serverInfo = new { name = "repay-wallet", version = "1.0.0" },
                    instructions = "RePay pays from the customer's vault. The agent searches and selects the product. Pass checkoutUrl when that URL already carries the cart, for example a Shopify checkout. If the store keeps the cart in the browser session, pass productUrl with quantity, variant, and notes instead; RePay builds the cart and uses the wallet handoff page when the store needs login or checkout details. amountMinor is the agent's estimate; the customer approves the final checkout total. No passwords, OTP, delivery data or card details belong in MCP. Select the enabled primary card automatically; only request a new card for no_saved_card. Present approvalUrl only for pending or needs_cvv. For needs_customer_action present the secure actionUrl. Never replay or duplicate an uncertain payment."
                });
            }
            if (method is "notifications/initialized" or "initialized")
                return Results.NoContent();
            if (method is "tools/list")
                return RpcOk(id, new { tools = Tools() });
            if (method is "resources/list")
                return RpcOk(id, new { resources = WalletMcpUi.Resources() });
            if (method is "resources/read")
            {
                var uri = root.TryGetProperty("params", out var resourceParams) && resourceParams.ValueKind == JsonValueKind.Object
                    && resourceParams.TryGetProperty("uri", out var uriEl) ? uriEl.GetString() : null;
                var resource = WalletMcpUi.Read(uri);
                return resource is null ? RpcError(id, -32002, "resource_not_found") : RpcOk(id, resource);
            }
            if (method is not "tools/call")
                return RpcError(id, -32601, "method_not_found");
            if (!root.TryGetProperty("params", out var parms) || parms.ValueKind != JsonValueKind.Object)
                return RpcError(id, -32602, "invalid_params");
            var name = parms.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            var args = parms.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object ? argsEl : default;
            if (args.ValueKind == JsonValueKind.Object && ContainsCardArgument(args))
                return ToolError(id, "card_data_rejected");
            if (args.ValueKind == JsonValueKind.Object && ContainsPersonalArgument(args))
                return ToolError(id, "personal_data_rejected");
            return name switch
            {
                "list_saved_cards" => await ListCards(id, db, cfg, ownerId, ct),
                "repay_pay" => await Pay(id, ctx, db, cfg, ownerId, args, agentName, agentVerified, agentKey, ct),
                "get_payment_status" => await Status(id, db, cfg, ownerId, args, ct),
                _ => ToolError(id, "unknown_tool")
            };
        }
    }

    private static object[] Tools() =>
    [
        Tool("list_saved_cards", "Optional: get masked cards when the customer asks to change cards. Do not call before every payment. defaultCardId is the enabled primary card or the only enabled card. Never show the card list or ask to add a card unless the customer requests it or no_saved_card is returned.", WalletMcpUi.AddCardUri,
            new { type = "object", properties = new { }, additionalProperties = false }),
        Tool("repay_pay", "Pay a prepared merchant checkout from the customer's vault. Pass checkoutUrl when it already carries the cart, for example a Shopify checkout. If the store keeps the cart in the browser session, pass productUrl instead, plus optional quantity, variant, and notes; RePay then builds the cart. When both are given, checkoutUrl is used only if it loads a non-empty checkout with payment fields; otherwise RePay falls back to productUrl. amountMinor is the estimated SAR total in halalas. The customer approves the final checkout total, including shipping. If that total differs, status includes newAmountMinor. Never pass credentials, OTP, delivery details or card data. The optional sandbox_auto mode is for a prepared isolated loopback checkout fixture only. Poll get_payment_status for the authoritative outcome.", WalletMcpUi.ConfirmUri,
            new { type = "object", required = new[] { "amountMinor", "currency" }, properties = new { checkoutMode = new { type = "string", @enum = new[] { "sandbox_auto" }, description = "Prepared loopback checkout fixture only." }, merchantId = new { type = "string" }, merchantName = new { type = "string" }, merchantHost = new { type = "string" }, checkoutUrl = new { type = "string" }, productUrl = new { type = "string" }, quantity = new { type = "integer", minimum = 1 }, variant = new { type = "string" }, notes = new { type = "string" }, amountMinor = new { type = "integer", minimum = 1 }, currency = new { type = "string", @enum = new[] { "SAR" } }, cardId = new { type = "string" }, productName = new { type = "string", maxLength = 200 } }, additionalProperties = false }),
        Tool("get_payment_status", "Read payment status, reason, masked card metadata, payment reference, actionUrl, fallbackUrl, and newAmountMinor when the final checkout total differs from the agent's amount. status stays pending, filled, failed, denied, expired, needs_cvv, or needs_customer_action. denied means the customer rejected the approval. reason is customer_rejected, expired, merchant_error, fill_failed, or card_removed when the payment did not complete. If status is needs_customer_action, send actionUrl to the customer in the chat so they can complete the store step or their bank's verification. Never returns card data or challenge codes.", WalletMcpUi.StatusUri,
            new { type = "object", required = new[] { "requestId" }, properties = new { requestId = new { type = "string" } }, additionalProperties = false })
    ];

    private static Dictionary<string, object?> Tool(string name, string description, string? uri, object schema)
    {
        var tool = new Dictionary<string, object?>
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema,
            ["annotations"] = new
            {
                readOnlyHint = name != "repay_pay",
                destructiveHint = name == "repay_pay",
                openWorldHint = name == "repay_pay",
                idempotentHint = name != "repay_pay"
            }
        };
        if (uri is not null) tool["_meta"] = WalletMcpUi.ToolMeta(uri);
        return tool;
    }

    private static async Task<IResult> ListCards(JsonElement? id, ConversationStore db, RePayOptions cfg, string ownerId, CancellationToken ct)
    {
        var saved = await db.ListWalletVaultCardsAsync(ownerId, ct);
        var cards = saved.Where(c => c.AgentEnabled).ToList();
        if (saved.Count > 0 && cards.Count == 0) return AgentPurchaseDisabled(id, cfg);
        if (saved.Count == 0)
            return NoSavedCard(id, cfg);
        var primary = WalletCardSelection.Select(saved, null);
        return ToolOk(id, new { status = "cards_available", cards = cards.Select(c => new AgentCardView(c.Id, c.Brand, c.Last4)), defaultCardId = primary?.Id });
    }

    private static async Task<IResult> Pay(JsonElement? id, HttpContext ctx, ConversationStore db, RePayOptions cfg, string ownerId, JsonElement args, string? agentName, bool agentVerified, string? agentKey, CancellationToken ct, bool directApi = false, AgentCheckoutDelivery? delivery = null)
    {
        IResult ReplyOk(object payload) => directApi ? Results.Json(payload, statusCode: payload is AgentPaymentView ? 201 : 200) : ToolOk(id, payload);
        IResult ReplyError(string code, object? details = null) => directApi
            ? Results.Json(new { status = code, reason = code, details }, statusCode: code is "merchant_integration_required" or "agent_checkout_unavailable" or "delivery_integration_required" ? 422 : code is "agent_purchase_disabled" or "card_selection_required" or "payment_not_created" ? 409 : 400)
            : ToolError(id, code, details);
        IResult ReplyPrepareFailure(CheckoutPrepareResult prepared) => directApi
            ? Results.Json(PrepareFailurePayload(prepared), statusCode: prepared.Status == "amount_mismatch" ? 409 : 422)
            : PrepareFailure(id, prepared);
        if (args.ValueKind != JsonValueKind.Object) return ReplyError("invalid_params");
        var checkoutUrl = args.TryGetProperty("checkoutUrl", out var urlEl) && urlEl.ValueKind == JsonValueKind.String ? urlEl.GetString() : null;
        var productUrl = args.TryGetProperty("productUrl", out var productUrlEl) && productUrlEl.ValueKind == JsonValueKind.String ? productUrlEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(checkoutUrl) && string.IsNullOrWhiteSpace(productUrl))
            return ReplyError("checkout_required", new { error = "checkout_required", message = "Pass checkoutUrl when it carries the cart, otherwise pass productUrl.", messageAr = "أرسل رابط الدفع إذا كانت السلة محفوظة فيه، وإلا أرسل رابط المنتج." });
        var primaryUrl = string.IsNullOrWhiteSpace(checkoutUrl) ? productUrl : checkoutUrl;
        if (!Uri.TryCreate(primaryUrl, UriKind.Absolute, out var checkoutUri)) return ReplyError("invalid_checkout");
        var merchantHost = args.TryGetProperty("merchantHost", out var hostEl) && hostEl.ValueKind == JsonValueKind.String ? hostEl.GetString() : checkoutUri.IdnHost;
        var host = WalletCardVaultRules.NormalizeHost(merchantHost);
        if (host is null || !host.Equals(checkoutUri.IdnHost, StringComparison.Ordinal)) return ReplyError("invalid_merchant");
        if (!string.IsNullOrWhiteSpace(productUrl) && (!Uri.TryCreate(productUrl, UriKind.Absolute, out var productUri) || !host.Equals(productUri.IdnHost, StringComparison.Ordinal)))
            return ReplyError("invalid_merchant");
        var mode = args.TryGetProperty("checkoutMode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String ? modeEl.GetString() : null;
        var sandboxAuto = mode == "sandbox_auto" || directApi;
        if (mode is not null && mode != "sandbox_auto") return ReplyError("invalid_checkout_mode");
        var synthetic = WalletCardVaultRules.IsIsolatedTestCheckout(primaryUrl, host, cfg);
        if (delivery is not null && (!directApi || !agentVerified || !synthetic
            || (!string.IsNullOrWhiteSpace(checkoutUrl) && !delivery.IsSyntheticFixture(checkoutUrl))
            || (!string.IsNullOrWhiteSpace(productUrl) && !delivery.IsSyntheticFixture(productUrl))))
            return ReplyError("delivery_integration_required");
        if (mode == "sandbox_auto" && !synthetic) return ReplyError("sandbox_only");
        if (!WalletCardVaultRules.TryCheckoutUrl(primaryUrl, host, synthetic || cfg.WalletCheckoutAllowLoopback && checkoutUri.IsLoopback, out var checkout)) return ReplyError("invalid_checkout");
        if (!synthetic && !WalletCardVaultRules.IsTrustedPaymentCheckout(checkout, host, cfg.WalletPaymentCheckoutHosts))
            return ReplyError("merchant_integration_required", new { error = "merchant_integration_required", message = "This exact merchant checkout origin must be reviewed before live payment. No merchant API is required for a supported transferable checkout.", messageAr = "يلزم مراجعة نطاق صفحة الدفع قبل الدفع الحقيقي." });
        string? productCheckout = null;
        if (!string.IsNullOrWhiteSpace(productUrl))
        {
            var productSynthetic = cfg.WalletCheckoutAllowLoopback && !cfg.RequireDurableDatabase && Uri.TryCreate(productUrl, UriKind.Absolute, out var loop) && loop.Scheme == Uri.UriSchemeHttp && loop.IdnHost == "127.0.0.1";
            if (!WalletCardVaultRules.TryCheckoutUrl(productUrl, host, productSynthetic, out productCheckout)) return ReplyError("invalid_checkout");
            if (!productSynthetic && !WalletCardVaultRules.IsTrustedPaymentCheckout(productCheckout, host, cfg.WalletPaymentCheckoutHosts))
                return ReplyError("merchant_integration_required", new { error = "merchant_integration_required", message = "The exact product origin must be reviewed before live payment.", messageAr = "يلزم مراجعة نطاق المنتج قبل الدفع الحقيقي." });
        }
        var currency = args.TryGetProperty("currency", out var curEl) && curEl.ValueKind == JsonValueKind.String ? curEl.GetString() : null;
        if (currency != "SAR" || !args.TryGetProperty("amountMinor", out var amountEl) || !amountEl.TryGetInt64(out var amount) || amount <= 0)
            return ReplyError("invalid_amount");
        // Display the verified host for live approvals, not agent-supplied branding.
        var merchantId = synthetic && args.TryGetProperty("merchantId", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        var merchantName = synthetic && args.TryGetProperty("merchantName", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;
        merchantId ??= host.Replace('.', '_').Replace('-', '_');
        merchantName ??= host;
        var cardId = args.TryGetProperty("cardId", out var cardEl) && cardEl.ValueKind == JsonValueKind.String ? cardEl.GetString() : null;
        var productRaw = args.TryGetProperty("productName", out var productEl) && productEl.ValueKind == JsonValueKind.String ? productEl.GetString() : null;
        if (args.TryGetProperty("productName", out productEl) && productEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) return ReplyError("invalid_product");
        if (!TrySanitizeProduct(productRaw, out var productName)) return ReplyError("invalid_product");
        var cards = await db.ListWalletVaultCardsAsync(ownerId, ct);
        var enabled = cards.Where(c => c.AgentEnabled).ToList();
        var requested = string.IsNullOrWhiteSpace(cardId) ? null : cards.FirstOrDefault(c => c.Id == cardId);
        if (cards.Count == 0) return ReplyOk(new { status = "no_saved_card", cards = Array.Empty<AgentCardView>(), addCardUrl = cfg.WalletBaseUrl.TrimEnd('/') + "/cards/add/" });
        if (enabled.Count == 0 || requested is { AgentEnabled: false }) return ReplyError("agent_purchase_disabled", AgentPurchaseDisabledDetails(cfg));
        if (!string.IsNullOrWhiteSpace(cardId) && requested is null) return ReplyError("payment_not_created");
        var selected = WalletCardSelection.Select(cards, cardId);
        if (selected is null)
            return ReplyError("card_selection_required", new { error = "card_selection_required", cards = enabled.Select(c => new AgentCardView(c.Id, c.Brand, c.Last4)), message = "Choose one enabled card; do not add another card." });
        cardId = selected.Id;
        // Keep isolated legacy fixtures for bank/CVV/payment status regression.
        // Never take this direct-approval path for a real network destination.
        if (synthetic && !sandboxAuto)
        {
            var direct = await db.CreateWalletVaultPaymentAsync(ownerId, cardId, merchantId, merchantName, host, checkout, amount, currency, DateTimeOffset.UtcNow, ct, agentName, productName, agentVerified, agentKey);
            return direct is null ? ReplyError("payment_not_created") : ReplyOk(View(cfg, direct));
        }
        var filler = ctx.RequestServices.GetService<ICheckoutFiller>();
        if (filler is null) return ReplyError("payment_not_created");
        var quantity = args.TryGetProperty("quantity", out var qtyEl) && qtyEl.TryGetInt32(out var qty) && qty > 0 ? qty : 1;
        var variant = args.TryGetProperty("variant", out var variantEl) && variantEl.ValueKind == JsonValueKind.String ? variantEl.GetString() : null;
        var notes = args.TryGetProperty("notes", out var notesEl) && notesEl.ValueKind == JsonValueKind.String ? notesEl.GetString() : null;
        var prepareId = Guid.NewGuid().ToString("N");
        var bound = false;
        try
        {
            CheckoutPrepareResult? prepared = null;
            var preparedOnly = false;
            if (!string.IsNullOrWhiteSpace(checkoutUrl))
            {
                prepared = await filler.PrepareProductAsync(new CheckoutPrepareRequest(
                    prepareId, ownerId, checkout, host, 1, null, null, amount, 0, null, PreparedCheckoutOnly: true, SandboxOnly: synthetic, Delivery: delivery), ct);
                preparedOnly = prepared.Status == "ready" && prepared.TotalMinor is > 0;
                if (!preparedOnly && productCheckout is not null && delivery is null)
                {
                    await filler.CloseChallengeAsync(prepareId);
                    prepareId = Guid.NewGuid().ToString("N");
                    prepared = null;
                }
            }
            if (prepared is null && productCheckout is not null)
            {
                var key = VaultCardCrypto.ParseKey(cfg.WalletCardVaultKey);
                var cookies = !synthetic || delivery is not null || key is null ? null : await db.ReadWalletMerchantSessionAsync(ownerId, host, key, ct);
                prepared = await filler.PrepareProductAsync(new CheckoutPrepareRequest(
                    prepareId, ownerId, productCheckout, host, quantity, variant, notes, amount, 0, cookies, PreparedCheckoutOnly: false, SandboxOnly: synthetic, Delivery: delivery), ct);
                if (synthetic && delivery is null && prepared.CookiesJson is not null && key is not null)
                    await db.SaveWalletMerchantSessionAsync(ownerId, host, key, prepared.CookiesJson, DateTimeOffset.UtcNow, ct);
            }
            if (prepared is null) return ReplyError("checkout_required");
            var handoff = prepared.Status is "merchant_login_required" or "merchant_signup_required" or "merchant_verification_required" or "merchant_details_required";
            if ((!synthetic || delivery is not null || !handoff) && (prepared.Status != "ready" || prepared.TotalMinor is not > 0))
                return ReplyPrepareFailure(prepared.Status == "ready" ? new CheckoutPrepareResult("amount_unavailable", prepared.TotalMinor) : prepared);
            var quoteAmount = handoff ? amount : prepared.TotalMinor!.Value;
            var storedUrl = !synthetic || preparedOnly ? new Uri(checkout).GetLeftPart(UriPartial.Authority) + "/" : productCheckout ?? checkout;
            var payment = await db.CreateWalletVaultPaymentAsync(ownerId, cardId, merchantId, merchantName, host, storedUrl, quoteAmount, currency, DateTimeOffset.UtcNow, ct, agentName, productName, agentVerified, agentKey, requiresPreparedSession: true, requestedAmountMinor: amount);
            if (payment is null) return ReplyError("payment_not_created");
            ProductCheckoutBrowser.Bind(prepareId, payment.Id);
            bound = true;
            var productMetadata = productCheckout ?? checkout;
            if (!synthetic) productMetadata = productCheckout is null ? storedUrl : new Uri(productMetadata).GetLeftPart(UriPartial.Path);
            await db.SaveWalletPaymentProductAsync(ownerId, payment.Id, productMetadata, quantity, variant, prepared.TotalMinor, ct);
            if (handoff)
            {
                var handoffUrl = cfg.WalletBaseUrl.TrimEnd('/') + "/handoff/" + payment.Id + "/";
                await db.SetWalletPaymentHandoffAsync(ownerId, payment.Id, prepared.Status, handoffUrl, DateTimeOffset.UtcNow.AddMinutes(10), ct);
                payment = await db.ReadWalletVaultPaymentAsync(ownerId, payment.Id, DateTimeOffset.UtcNow, ct) ?? payment;
            }
            return ReplyOk(View(cfg, payment) with { CheckoutMode = preparedOnly ? "agent_checkout" : "product_checkout", TestMode = synthetic });
        }
        finally
        {
            if (!bound) await filler.CloseChallengeAsync(prepareId);
        }
    }

    private static async Task<IResult> Status(JsonElement? id, ConversationStore db, RePayOptions cfg, string ownerId, JsonElement args, CancellationToken ct)
    {
        var requestId = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("requestId", out var req) ? req.GetString() : null;
        if (!WalletSecurity.IsOpaqueReviewId(requestId)) return ToolError(id, "invalid_request");
        var payment = await db.ReadWalletVaultPaymentAsync(ownerId, requestId!, DateTimeOffset.UtcNow, ct);
        return payment is null ? ToolError(id, "not_found") : ToolOk(id, View(cfg, payment));
    }

    private static AgentPaymentView View(RePayOptions cfg, WalletVaultPayment payment) => new(
        payment.Id, payment.Status, payment.Status is "pending" or "needs_cvv" ? cfg.WalletBaseUrl.TrimEnd('/') + "/approval/" + payment.Id + "/" : null,
        payment.Id, payment.MerchantName, payment.AmountMinor, payment.Currency, payment.Brand, payment.Last4, payment.PaymentReference,
        payment.Status == "needs_customer_action" ? payment.ActionUrl : null,
        payment.Status == "needs_customer_action" && cfg.WalletCheckoutAllowLoopback && !cfg.RequireDurableDatabase && payment.MerchantHost == "127.0.0.1" ? payment.FallbackUrl : null,
        payment.Status == "needs_customer_action"
            ? payment.FailureReason is "merchant_login_required" or "merchant_signup_required" or "merchant_verification_required" or "merchant_details_required"
                ? "send actionUrl to the customer so they can sign in or enter the store checkout details, then keep polling"
                : "send actionUrl to the customer in the chat so they can complete their bank's verification; never ask for their verification code or credentials"
            : payment.FailureReason == "checkout_outcome_unknown" ? "The payment outcome is unknown. Do not initiate another purchase; verify the existing order with the merchant." : null,
        payment.ProductName,
        payment.FailureReason ?? (payment.Status == "denied" ? "customer_denied" : payment.Status == "expired" ? "expired" : payment.Status == "failed" ? "fill_error" : null),
        TestMode: cfg.WalletCheckoutAllowLoopback && !cfg.RequireDurableDatabase && payment.MerchantHost == "127.0.0.1",
        MerchantSiteUrl: payment.Status == "needs_customer_action" && (payment.FailureReason is "merchant_login_required" or "merchant_signup_required")
            ? WalletCardVaultRules.MerchantSiteUrl(payment.MerchantHost) : null,
        NewAmountMinor: payment.RequestedAmountMinor is { } requested && requested != payment.AmountMinor ? payment.AmountMinor : null);

    private static string? ReadClientName(JsonElement root)
    {
        if (!root.TryGetProperty("params", out var parms) || parms.ValueKind != JsonValueKind.Object) return null;
        if (!parms.TryGetProperty("clientInfo", out var info) || info.ValueKind != JsonValueKind.Object) return null;
        return info.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? SanitizeLabel(name.GetString(), 80) : null;
    }

    private static string? AgentName(string? clientName, string? label) =>
        SanitizeLabel(clientName, 80) ?? SanitizeLabel(label, 80);

    private static bool TrySanitizeProduct(string? raw, out string? product)
    {
        product = null;
        if (raw is null) return true;
        var cleaned = SanitizeLabel(raw, 200);
        if (raw.Trim().Length > 200) return false;
        product = cleaned;
        return cleaned is not null || string.IsNullOrWhiteSpace(raw);
    }

    private static string? SanitizeLabel(string? raw, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var cleaned = new string(raw.Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (cleaned.Length == 0 || cleaned.Length > max) return null;
        return cleaned;
    }

    private static bool ContainsPersonalArgument(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Any(ContainsPersonalArgument);
        if (value.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in value.EnumerateObject())
        {
            var key = new string(property.Name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
            if (key is "password" or "passcode" or "otp" or "verificationcode" or "onetimecode"
                or "email" or "phone" or "mobile" or "address" or "shippingaddress" or "billingaddress"
                or "street" or "postalcode" or "credentials" or "accesstoken" or "refreshtoken" or "sessioncookie")
                return true;
            if (ContainsPersonalArgument(property.Value)) return true;
        }
        return false;
    }

    private static bool ContainsCardArgument(JsonElement args)
    {
        foreach (var property in args.EnumerateObject())
        {
            var key = property.Name;
            if (key.Contains("cvv", StringComparison.OrdinalIgnoreCase) || key.Contains("cvc", StringComparison.OrdinalIgnoreCase)
                || key.Contains("pan", StringComparison.OrdinalIgnoreCase) || key.Equals("number", StringComparison.OrdinalIgnoreCase)
                || key.Contains("cardNumber", StringComparison.OrdinalIgnoreCase) || key.Contains("card_number", StringComparison.OrdinalIgnoreCase))
                return true;
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                var raw = property.Value.GetString() ?? "";
                var compact = raw.Replace(" ", "").Replace("-", "");
                if (compact.Length is >= 13 and <= 19 && compact.All(char.IsDigit) && VaultCardCrypto.Luhn(compact))
                    return true;
            }
        }
        return false;
    }

    private static IResult UnauthorizedMcp(HttpContext ctx, RePayOptions cfg)
    {
        var issuer = WalletOAuthEndpoints.Issuer(cfg);
        ctx.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{issuer}/.well-known/oauth-protected-resource\"";
        return Results.Json(new { error = "unauthorized" }, statusCode: 401);
    }

    private static string? Bearer(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null;
    }

    private static string NegotiatedVersion(JsonElement root)
    {
        var requested = root.TryGetProperty("params", out var parms) && parms.ValueKind == JsonValueKind.Object
            && parms.TryGetProperty("protocolVersion", out var version) ? version.GetString() : null;
        return requested is "2025-06-18" or "2025-03-26" or "2024-11-05" ? requested : "2025-06-18";
    }

    private static bool AuthorizedAgent(HttpContext ctx, RePayOptions cfg)
    {
        var expected = cfg.WalletMcpSandboxToken;
        if (string.IsNullOrWhiteSpace(expected) || expected.Length < 16) return false;
        var header = ctx.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "";
        var left = Encoding.UTF8.GetBytes(token);
        var right = Encoding.UTF8.GetBytes(expected);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static IResult ToolOk(JsonElement? id, object payload) =>
        RpcOk(id, new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(payload, Json) } }, structuredContent = payload, isError = false });

    private static IResult NoSavedCard(JsonElement? id, RePayOptions cfg) =>
        ToolOk(id, new { status = "no_saved_card", cards = Array.Empty<AgentCardView>(), addCardUrl = cfg.WalletBaseUrl.TrimEnd('/') + "/cards/add/" });

    private static IResult AgentPurchaseDisabled(JsonElement? id, RePayOptions cfg) =>
        ToolError(id, "agent_purchase_disabled", AgentPurchaseDisabledDetails(cfg));

    private static object AgentPurchaseDisabledDetails(RePayOptions cfg)
    {
        var cardsUrl = cfg.WalletBaseUrl.TrimEnd('/') + "/cards/";
        var details = new
        {
            error = "agent_purchase_disabled",
            message = "The customer must enable الشراء عبر الوكيل on the card in the wallet.",
            messageAr = "يجب على العميل تفعيل الشراء عبر الوكيل على البطاقة في المحفظة.",
            cardsUrl,
        };
        return details;
    }

    private static IResult PrepareFailure(JsonElement? id, CheckoutPrepareResult prepared) =>
        ToolOk(id, PrepareFailurePayload(prepared));

    private static object PrepareFailurePayload(CheckoutPrepareResult prepared)
    {
        var (ar, en, next) = prepared.Status switch
        {
            "merchant_details_required" => ("يلزم أن يجهّز الوكيل جلسة دفع مكتملة ببيانات التوصيل.", "The checkout is missing delivery details.", "Use a transferable checkout already prepared with consented delivery details; do not request private details in MCP."),
            "delivery_integration_required" => ("تكامل التوصيل مع هذا المتجر غير جاهز.", "The delivery integration is not enabled for this merchant.", "Do not transfer personal data or bank codes through MCP; use an approved merchant integration."),
            "agent_checkout_unavailable" => ("جلسة الدفع غير متاحة لري باي.", "The checkout session cannot be transferred.", "The agent must provide a merchant-authorized transferable checkout. RePay does not create a cart. Never submit again after approval."),
            "variant_required" => ("يلزم اختيار خيار المنتج قبل الدفع.", "A product option must be selected before payment.", "The agent must resolve the option and prepare the checkout before calling RePay."),
            "merchant_unsupported" => ("تعذر الوصول إلى صفحة المتجر.", "The merchant page could not be accessed.", "Ask the agent for an accessible prepared checkout link; do not claim that the merchant is categorically unsupported."),
            "cart_failed" => ("تعذر تجهيز صفحة المتجر أو السلة.", "The store page or cart could not be prepared.", "The agent must prepare an accessible checkout and call with checkoutUrl; never send a product URL."),
            "checkout_form_not_found" => ("لم نجد نموذج دفع بالبطاقة في الصفحة.", "No usable card payment form was found.", "Do not request approval. Try an accessible checkout URL with card payment selected."),
            "amount_unavailable" => ("تعذر التحقق من إجمالي الدفع.", "The checkout total could not be verified.", "Do not request approval until the total is available."),
            "amount_mismatch" => ("المبلغ النهائي لا يطابق المبلغ المطلوب.", "The verified checkout total differs from the requested amount.", "Call repay_pay again with the new total."),
            "out_of_stock" => ("المنتج غير متوفر.", "The product is out of stock.", "Ask the customer for another product."),
            "variant_not_found" => ("الخيار المطلوب غير موجود.", "The requested option was not found.", "Ask the customer to choose an available option."),
            _ => ("تعذر تجهيز الدفع.", "The payment could not be prepared.", "Try a verified agent-prepared checkout link.")
        };
        return new
        {
            status = prepared.Status,
            reason = prepared.Status,
            message_ar = ar,
            message_en = en,
            nextStep = next,
            options = prepared.Options,
            newAmountMinor = prepared.TotalMinor
        };
    }

    private static IResult ToolError(JsonElement? id, string code, object? details = null) =>
        details is null
            ? RpcOk(id, new { content = new[] { new { type = "text", text = code } }, isError = true })
            : RpcOk(id, new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(details) } }, structuredContent = details, isError = true });

    private static IResult RpcOk(JsonElement? id, object result) =>
        Results.Json(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });

    private static IResult RpcError(JsonElement? id, int code, string message) =>
        Results.Json(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new { code, message } });
}
