using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace RePay.WhatsAppPoc.Services;

public static class WalletMcpEndpoints
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static void MapWalletMcp(this WebApplication app)
    {
        app.MapGet("/mcp", () => Results.StatusCode(StatusCodes.Status405MethodNotAllowed)).RequireCors("oauth-public");
        app.MapPost("/mcp", HandleAsync).RequireCors("oauth-public").RequireRateLimiting("wallet-auth");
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
            var access = bearer is null ? null : await db.ReadWalletOAuthAccessAsync(bearer, DateTimeOffset.UtcNow, ct);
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
                    instructions = "Find the product, present available store/variant/delivery options in the conversation and use the customer-selected options. In a sandbox fixture, use checkoutMode=sandbox_auto with an already prepared transferable checkoutUrl if available and productUrl for fallback. Otherwise call repay_pay with productUrl; do not ask the customer to prepare a cart or list cards first. The server selects the enabled primary card automatically. Only ask to add a card when status is no_saved_card and addCardUrl is returned. Only present approvalUrl for pending or needs_cvv with a positive amount. For needs_customer_action present actionUrl and poll get_payment_status. Never request passwords, verification codes or personal delivery details in the chat or pass them in MCP arguments. Use the verified merchant sign-in or secure wallet action; signup happens on the merchant website. If preparation fails, explain the precise reason. Use search_products only if you cannot search the web yourself."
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
                "search_products" => await SearchProducts(id, ctx, args, ct),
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
        Tool("search_products", "Use only if you cannot search the web yourself. Search configured stores and return real product pages. Never invent a product.", null,
            new { type = "object", required = new[] { "query" }, properties = new { query = new { type = "string" }, maxPrice = new { type = "number" }, currency = new { type = "string" }, country = new { type = "string" } }, additionalProperties = false }),
        Tool("repay_pay", "Give us the product page URL; RePay adds it to cart, completes checkout and fills the card after the customer approves. Do not ask the customer to prepare a cart. checkoutUrl remains accepted for an already prepared checkout. sandbox_auto is for the isolated loopback merchant fixture only: first try its transferable checkoutUrl, and fall back to productUrl before approval if no checkout session is available. Never supply passwords, tokens or card details in arguments. amountMinor is the product price in halalas. Returns approvalUrl only for a pending approval, or an explicit error or required customer action. Never returns card data or a full address. The customer confirms on wallet.repay.sa. Keep polling get_payment_status. If status becomes needs_customer_action, send actionUrl to the customer.", WalletMcpUi.ConfirmUri,
            new { type = "object", required = new[] { "amountMinor", "currency" }, properties = new { checkoutMode = new { type = "string", @enum = new[] { "sandbox_auto" }, description = "Isolated loopback checkout fixture only; omit for existing flow." }, productUrl = new { type = "string" }, quantity = new { type = "integer" }, variant = new { type = "string" }, notes = new { type = "string" }, merchantId = new { type = "string" }, merchantName = new { type = "string" }, merchantHost = new { type = "string" }, checkoutUrl = new { type = "string" }, amountMinor = new { type = "integer" }, currency = new { type = "string" }, cardId = new { type = "string" }, productName = new { type = "string", maxLength = 200 } }, additionalProperties = false }),
        Tool("get_payment_status", "Read payment status, reason, masked card metadata, payment reference, actionUrl, and fallbackUrl. status stays pending, filled, failed, denied, expired, needs_cvv, or needs_customer_action. denied means the customer rejected the approval. reason is customer_rejected, expired, merchant_error, fill_failed, or card_removed when the payment did not complete. If status is needs_customer_action, send actionUrl to the customer in the chat so they can complete their bank's verification. Never returns card data or challenge codes.", WalletMcpUi.StatusUri,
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
                openWorldHint = name is "search_products" or "repay_pay",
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

    private static async Task<IResult> SearchProducts(JsonElement? id, HttpContext ctx, JsonElement args, CancellationToken ct)
    {
        var search = ctx.RequestServices.GetService<WalletProductSearch>();
        if (search is null) return ToolError(id, "search_unavailable");
        var query = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("query", out var queryEl) ? queryEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(query)) return ToolError(id, "invalid_query");
        decimal? maxPrice = args.TryGetProperty("maxPrice", out var priceEl) && priceEl.TryGetDecimal(out var price) ? price : null;
        var currency = args.TryGetProperty("currency", out var curEl) ? curEl.GetString() ?? "SAR" : "SAR";
        var country = args.TryGetProperty("country", out var countryEl) ? countryEl.GetString() ?? "SA" : "SA";
        var results = await search.SearchAsync(query, maxPrice, currency, country, ct);
        return ToolOk(id, new { results });
    }

    private static async Task<IResult> Pay(JsonElement? id, HttpContext ctx, ConversationStore db, RePayOptions cfg, string ownerId, JsonElement args, string? agentName, bool agentVerified, string? agentKey, CancellationToken ct)
    {
        if (args.ValueKind != JsonValueKind.Object) return ToolError(id, "invalid_params");
        var productUrl = args.TryGetProperty("productUrl", out var productUrlEl) ? productUrlEl.GetString() : null;
        var merchantHost = args.TryGetProperty("merchantHost", out var hostEl) ? hostEl.GetString() : null;
        var explicitCheckoutUrl = args.TryGetProperty("checkoutUrl", out var urlEl) ? urlEl.GetString() : null;
        var checkoutUrl = explicitCheckoutUrl ?? productUrl;
        if (string.IsNullOrWhiteSpace(merchantHost) && Uri.TryCreate(checkoutUrl, UriKind.Absolute, out var productUri))
            merchantHost = productUri.IdnHost;
        var mode = args.TryGetProperty("checkoutMode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String ? modeEl.GetString() : null;
        var sandboxAuto = mode == "sandbox_auto";
        if (mode is not null && !sandboxAuto) return ToolError(id, "invalid_checkout_mode");
        if (sandboxAuto && (!cfg.WalletCheckoutAllowLoopback || cfg.RequireDurableDatabase))
            return ToolError(id, "sandbox_only");
        var merchantId = args.TryGetProperty("merchantId", out var idEl) ? idEl.GetString() : null;
        var merchantName = args.TryGetProperty("merchantName", out var nameEl) ? nameEl.GetString() : null;
        var currency = args.TryGetProperty("currency", out var curEl) ? curEl.GetString() : null;
        var cardId = args.TryGetProperty("cardId", out var cardEl) ? cardEl.GetString() : null;
        var productRaw = args.TryGetProperty("productName", out var productEl) && productEl.ValueKind == JsonValueKind.String ? productEl.GetString() : null;
        if (args.TryGetProperty("productName", out productEl) && productEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            return ToolError(id, "invalid_product");
        if (!TrySanitizeProduct(productRaw, out var productName)) return ToolError(id, "invalid_product");
        if (!args.TryGetProperty("amountMinor", out var amountEl) || !amountEl.TryGetInt64(out var amount))
            return ToolError(id, "invalid_amount");
        var host = WalletCardVaultRules.NormalizeHost(merchantHost);
        if (host is null) return ToolError(id, "invalid_merchant");
        if (!WalletCardVaultRules.TryCheckoutUrl(checkoutUrl, host, cfg.WalletCheckoutAllowLoopback, out var checkout))
            return ToolError(id, "invalid_checkout");
        string? fallbackProduct = null;
        if (sandboxAuto)
        {
            var checkoutUri = new Uri(checkout);
            if (checkoutUri.Scheme != Uri.UriSchemeHttp || checkoutUri.Host != "127.0.0.1")
                return ToolError(id, "sandbox_only");
            if (!string.IsNullOrWhiteSpace(productUrl))
            {
                if (!WalletCardVaultRules.TryCheckoutUrl(productUrl, host, true, out var verifiedProduct)
                    || new Uri(verifiedProduct).GetLeftPart(UriPartial.Authority) != checkoutUri.GetLeftPart(UriPartial.Authority))
                    return ToolError(id, "invalid_checkout");
                fallbackProduct = verifiedProduct;
            }
            if (currency != "SAR" || amount <= 0) return ToolError(id, "invalid_amount");
        }
        merchantId ??= host.Replace('.', '_');
        merchantName ??= host;
        var cards = await db.ListWalletVaultCardsAsync(ownerId, ct);
        var enabled = cards.Where(c => c.AgentEnabled).ToList();
        var requested = string.IsNullOrWhiteSpace(cardId) ? null : cards.FirstOrDefault(c => c.Id == cardId);
        if (cards.Count == 0) return NoSavedCard(id, cfg);
        if (enabled.Count == 0 || requested is { AgentEnabled: false })
            return AgentPurchaseDisabled(id, cfg);
        if (!string.IsNullOrWhiteSpace(cardId) && requested is null)
            return ToolError(id, "payment_not_created");
        var selected = WalletCardSelection.Select(cards, cardId);
        if (selected is null)
            return ToolError(id, "card_selection_required", new { error = "card_selection_required", cards = enabled.Select(c => new AgentCardView(c.Id, c.Brand, c.Last4)), message = "Choose one enabled card; do not add another card." });
        cardId = selected.Id;
        if (string.IsNullOrWhiteSpace(productUrl) && !sandboxAuto)
        {
            var direct = await db.CreateWalletVaultPaymentAsync(ownerId, cardId, merchantId, merchantName, host, checkout, amount, currency ?? "", DateTimeOffset.UtcNow, ct, agentName, productName, agentVerified, agentKey);
            return direct is null ? ToolError(id, "payment_not_created") : ToolOk(id, View(cfg, direct));
        }
        var quantity = args.TryGetProperty("quantity", out var qtyEl) && qtyEl.TryGetInt32(out var qty) && qty > 0 ? qty : 1;
        var variant = args.TryGetProperty("variant", out var variantEl) ? variantEl.GetString() : null;
        var notes = args.TryGetProperty("notes", out var notesEl) ? notesEl.GetString() : null;
        var filler = ctx.RequestServices.GetService<ICheckoutFiller>();
        if (filler is null) return ToolError(id, "payment_not_created");
        var key = VaultCardCrypto.ParseKey(cfg.WalletCardVaultKey);
        var cookies = key is null ? null : await db.ReadWalletMerchantSessionAsync(ownerId, host, key, ct);
        var prepareId = Guid.NewGuid().ToString("N");
        var preparedOnly = sandboxAuto && !string.IsNullOrWhiteSpace(explicitCheckoutUrl);
        var checkoutMode = preparedOnly ? "agent_checkout" : "repay_checkout";
        var prepared = await filler.PrepareProductAsync(new CheckoutPrepareRequest(
            prepareId, ownerId, checkout, host, quantity, variant, notes, amount,
            preparedOnly ? 0 : cfg.WalletCheckoutOverageCapMinor, preparedOnly || sandboxAuto ? null : cookies, preparedOnly, sandboxAuto), ct);
        // Switch only when the transferable session could not be prepared, before
        // any payment/approval was created. A changed total requires a fresh quote.
        if (preparedOnly && (prepared.Status is "agent_checkout_unavailable" or "cart_failed" or "merchant_unsupported" or "checkout_form_not_found")
            && fallbackProduct is not null)
        {
            await filler.CloseChallengeAsync(prepareId);
            prepareId = Guid.NewGuid().ToString("N");
            checkout = fallbackProduct;
            checkoutMode = "repay_checkout";
            prepared = await filler.PrepareProductAsync(new CheckoutPrepareRequest(
                prepareId, ownerId, checkout, host, quantity, variant, notes, amount, cfg.WalletCheckoutOverageCapMinor, null, SandboxOnly: true), ct);
        }
        if (!sandboxAuto && prepared.CookiesJson is not null && key is not null)
            await db.SaveWalletMerchantSessionAsync(ownerId, host, key, prepared.CookiesJson, DateTimeOffset.UtcNow, ct);
        var handoff = prepared.Status is "merchant_login_required" or "merchant_signup_required" or "merchant_verification_required" or "merchant_details_required";
        if (!handoff && prepared.Status != "ready")
        {
            await filler.CloseChallengeAsync(prepareId);
            return PrepareFailure(id, prepared);
        }
        if (!handoff && prepared.TotalMinor is not > 0)
        {
            await filler.CloseChallengeAsync(prepareId);
            return PrepareFailure(id, new CheckoutPrepareResult("amount_unavailable"));
        }
        var quoteAmount = handoff ? amount : prepared.TotalMinor!.Value;
        var payment = await db.CreateWalletVaultPaymentAsync(ownerId, cardId, merchantId, merchantName, host, checkout, quoteAmount, currency ?? "", DateTimeOffset.UtcNow, ct, agentName, productName, agentVerified, agentKey, requiresPreparedSession: true);
        if (payment is null)
        {
            await filler.CloseChallengeAsync(prepareId);
            return ToolError(id, "payment_not_created");
        }
        ProductCheckoutBrowser.Bind(prepareId, payment.Id);
        await db.SaveWalletPaymentProductAsync(ownerId, payment.Id, checkout, quantity, variant, prepared.TotalMinor, ct);
        if (handoff)
        {
            var handoffUrl = cfg.WalletBaseUrl.TrimEnd('/') + "/handoff/" + payment.Id + "/";
            await db.SetWalletPaymentHandoffAsync(ownerId, payment.Id, prepared.Status, handoffUrl, DateTimeOffset.UtcNow.AddMinutes(10), ct);
            payment = await db.ReadWalletVaultPaymentAsync(ownerId, payment.Id, DateTimeOffset.UtcNow, ct) ?? payment;
        }
        var view = View(cfg, payment);
        return ToolOk(id, sandboxAuto ? view with { CheckoutMode = checkoutMode, TestMode = true } : view);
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
        payment.Status == "needs_customer_action" ? payment.FallbackUrl : null,
        payment.Status == "needs_customer_action"
            ? payment.FailureReason is "merchant_login_required" or "merchant_signup_required" or "merchant_verification_required" or "merchant_details_required"
                ? "Send actionUrl to the customer. If the customer needs an account, present merchantSiteUrl (when present) so they register on the selected merchant site, then return to actionUrl. Never collect credentials, verification codes, or personal details in chat. Keep polling."
                : "send actionUrl to the customer in the chat so they can complete their bank's verification"
            : payment.FailureReason == "checkout_outcome_unknown" ? "The payment outcome is unknown. Do not initiate another purchase; verify the existing order with the merchant." : null,
        payment.ProductName,
        payment.FailureReason ?? (payment.Status == "denied" ? "customer_denied" : payment.Status == "expired" ? "expired" : payment.Status == "failed" ? "fill_error" : null),
        TestMode: cfg.WalletCheckoutAllowLoopback && payment.RequiresPreparedSession && payment.MerchantHost == "127.0.0.1",
        MerchantSiteUrl: payment.Status == "needs_customer_action" && (payment.FailureReason is "merchant_login_required" or "merchant_signup_required")
            ? WalletCardVaultRules.MerchantSiteUrl(payment.MerchantHost) : null);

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

    private static IResult AgentPurchaseDisabled(JsonElement? id, RePayOptions cfg)
    {
        var cardsUrl = cfg.WalletBaseUrl.TrimEnd('/') + "/cards/";
        var details = new
        {
            error = "agent_purchase_disabled",
            message = "The customer must enable الشراء عبر الوكيل on the card in the wallet.",
            messageAr = "يجب على العميل تفعيل الشراء عبر الوكيل على البطاقة في المحفظة.",
            cardsUrl,
        };
        return ToolError(id, "agent_purchase_disabled", details);
    }

    private static IResult PrepareFailure(JsonElement? id, CheckoutPrepareResult prepared)
    {
        var (ar, en, next) = prepared.Status switch
        {
            "agent_checkout_unavailable" => ("جلسة الدفع غير متاحة لري باي.", "The checkout session cannot be transferred.", "If no transaction has started, call again with a supported product URL for RePay Checkout; never submit again after approval."),
            "variant_required" => ("يلزم اختيار خيار المنتج قبل الدفع.", "A product option must be selected before payment.", "Present the returned options directly in the conversation, ask only for the unresolved choice, then call repay_pay again with variant. Do not redirect the customer to build a cart."),
            "merchant_unsupported" => ("تعذر الوصول إلى صفحة المتجر.", "The merchant page could not be accessed.", "Try another accessible product link; do not claim that the merchant is categorically unsupported."),
            "quantity_unsupported" => ("هذا المسار يدعم تجهيز قطعة واحدة حاليًا.", "This checkout route currently supports one item.", "Tell the customer the limit; never silently change the quantity."),
            "cart_failed" => ("تعذر تجهيز صفحة المتجر أو السلة.", "The store page or cart could not be prepared.", "Try another product URL or an accessible checkout page as productUrl."),
            "checkout_form_not_found" => ("لم نجد نموذج دفع بالبطاقة في الصفحة.", "No usable card payment form was found.", "Do not request approval. Try an accessible checkout URL with card payment selected."),
            "amount_unavailable" => ("تعذر التحقق من إجمالي الدفع.", "The checkout total could not be verified.", "Do not request approval until the total is available."),
            "amount_mismatch" => ("المبلغ النهائي أعلى من المبلغ المعتمد.", "The checkout total is higher than the approved amount.", "Call repay_pay again with the new total."),
            "out_of_stock" => ("المنتج غير متوفر.", "The product is out of stock.", "Ask the customer for another product."),
            "variant_not_found" => ("الخيار المطلوب غير موجود.", "The requested option was not found.", "Ask the customer to choose an available option."),
            _ => ("تعذر تجهيز الدفع.", "The payment could not be prepared.", "Try another store link.")
        };
        return ToolOk(id, new
        {
            status = prepared.Status,
            reason = prepared.Status,
            message_ar = ar,
            message_en = en,
            nextStep = next,
            options = prepared.Options,
            newAmountMinor = prepared.TotalMinor
        });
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
