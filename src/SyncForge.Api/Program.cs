using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SyncForge.Core;
using SyncForge.Infrastructure;

if (args.Contains("--hash-password"))
{
    var password = Console.ReadLine();
    if (password is not { Length: >= 12 and <= 256 })
        throw new InvalidOperationException("Provide a password between 12 and 256 characters on standard input.");
    Console.WriteLine(new PasswordHasher<string>().HashPassword("", password));
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenApi();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<PartnerAccess>();
builder.Services.AddSyncForge(builder.Configuration);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(allowIntegerValues: false)));
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = Documents.MaxBytes + 16384);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = Documents.MaxBytes + 16384);
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "syncforge.session";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.LoginPath = "/api/auth/login";
    options.ExpireTimeSpan = TimeSpan.FromHours(8);
});
builder.Services.AddAuthorization(options => options.AddPolicy("admin", policy => policy.RequireRole("Administrator")));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var login = context.Request.Path == "/api/auth/login";
        var ip = context.Connection.RemoteIpAddress;
        // Dashboard polling by a signed-in user should not consume the write or login allowance.
        var partition = login ? $"login:{ip}" :
            HttpMethods.IsGet(context.Request.Method) && context.User.Identity is { IsAuthenticated: true, Name: { } account }
                ? $"reads:{account}"
                : $"requests:{ip}";
        return RateLimitPartition.GetFixedWindowLimiter(partition, _ =>
            new FixedWindowRateLimiterOptions { PermitLimit = login ? 12 : 180, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
});
var origins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? ["http://localhost:5174"];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy.WithOrigins(origins)
    .AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
var app = builder.Build();
if (args.Contains("--migrate") || args.Contains("--seed"))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<SyncDb>();
    await db.Database.MigrateAsync();
    if (args.Contains("--seed")) await Demo.Seed(db);
    return;
}
app.UseCors();
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();
app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    if (context.Request.Path.StartsWithSegments("/api"))
        context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Method is "POST" or "PUT" or "PATCH" or "DELETE" &&
        context.Request.Headers.TryGetValue("Origin", out var origin) &&
        !origins.Contains(origin.ToString(), StringComparer.Ordinal))
    {
        context.Response.StatusCode = 403;
        return;
    }
    try { await next(); }
    catch (DocumentException ex)
    {
        await Results.Problem(statusCode: 422, title: ex.Message,
            extensions: new Dictionary<string, object?> { ["issues"] = ex.Issues }).ExecuteAsync(context);
    }
    catch (Azure.RequestFailedException ex) when (ex.Status == 404 && !context.Response.HasStarted)
    {
        await Results.Problem(statusCode: 404, title: "The referenced storage object is unavailable.").ExecuteAsync(context);
    }
    catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
        ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 })
    {
        await Results.Problem(statusCode: 409, title: "The record changed or already exists. Refresh and try again.").ExecuteAsync(context);
    }
});
app.MapOpenApi().RequireAuthorization();
app.MapGet("/api/health", async (SyncDb db, CancellationToken cancel) =>
{
    using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
    budget.CancelAfter(TimeSpan.FromSeconds(4));
    try
    {
        var settings = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(db.Database.GetConnectionString());
        settings.ConnectRetryCount = 0;
        settings.ConnectTimeout = 3;
        await CheckSql(settings.ConnectionString, budget.Token).WaitAsync(budget.Token);
        return Results.Ok(new { status = "Healthy", database = "SQL Server" });
    }
    catch (Exception ex) when (!cancel.IsCancellationRequested &&
        ex is Microsoft.Data.SqlClient.SqlException or OperationCanceledException or InvalidOperationException)
    {
        return Results.Json(new { status = "Unavailable", database = "SQL Server" }, statusCode: 503);
    }

    static async Task CheckSql(string connectionString, CancellationToken token)
    {
        // This probe owns its connection because driver cancellation can outlive the HTTP readiness budget.
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        command.CommandTimeout = 3;
        await command.ExecuteScalarAsync(token);
    }
});

app.MapPost("/api/auth/login", async (Login input, IConfiguration config, HttpContext context) =>
{
    var account = input.Username;
    if (account is not { Length: > 0 and <= 40 } || !account.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        return Results.Unauthorized();
    var role = account == "admin" ? "Administrator" : "Operator";
    var hash = account switch
    {
        "admin" => config["Auth:AdministratorHash"],
        "operator" => config["Auth:OperatorHash"],
        _ => config[$"Auth:Operators:{account}:Hash"]
    };
    if (string.IsNullOrWhiteSpace(hash) || string.IsNullOrEmpty(input.Password) || input.Password.Length > 256)
        return Results.Unauthorized();
    var verify = new PasswordHasher<string>().VerifyHashedPassword(input.Username ?? "", hash, input.Password);
    if (verify == PasswordVerificationResult.Failed) return Results.Unauthorized();
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, input.Username!), new Claim(ClaimTypes.Role, role)],
        CookieAuthenticationDefaults.AuthenticationScheme);
    await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.SignInAsync(context, new ClaimsPrincipal(identity));
    return Results.Ok(new { username = input.Username, role });
});
app.MapPost("/api/auth/logout", async (HttpContext context) =>
{
    await Microsoft.AspNetCore.Authentication.AuthenticationHttpContextExtensions.SignOutAsync(context);
    return Results.NoContent();
}).RequireAuthorization();
app.MapGet("/api/auth/session", (ClaimsPrincipal user) => new
{
    username = user.Identity!.Name, role = user.FindFirstValue(ClaimTypes.Role)
}).RequireAuthorization();

var api = app.MapGroup("/api").RequireAuthorization();
api.MapGet("/health/storage", async (PayloadStore blobs, Azure.Storage.Queues.QueueClient queue, CancellationToken ct) =>
{
    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
    budget.CancelAfter(TimeSpan.FromSeconds(4));
    var blob = Probe(() => blobs.Exists(budget.Token));
    var processing = Probe(async () => (await queue.ExistsAsync(budget.Token)).Value);
    return new { blob = await blob, queue = await processing };

    async Task<string> Probe(Func<Task<bool>> check)
    {
        try { return await check() ? "Healthy" : "Initializing"; }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is Azure.RequestFailedException or HttpRequestException or OperationCanceledException)
        { return "Unavailable"; }
    }
});
api.MapGet("/health/worker", async (SyncDb db, PayloadStore blobs, CancellationToken ct) =>
{
    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
    budget.CancelAfter(TimeSpan.FromSeconds(4));
    DateTimeOffset? heartbeat = null;
    var now = DateTimeOffset.UtcNow;
    var status = "Unavailable";
    try
    {
        var bytes = await blobs.Get("operations/worker-heartbeat", budget.Token);
        if (DateTimeOffset.TryParse(Encoding.UTF8.GetString(bytes), out var stamp))
        {
            heartbeat = stamp;
            status = now - stamp <= TimeSpan.FromSeconds(30) ? "Healthy" : "Stale";
        }
    }
    catch (Azure.RequestFailedException ex) when (ex.Status == 404) { status = "Initializing"; }
    catch (Exception ex) when (!ct.IsCancellationRequested &&
        ex is Azure.RequestFailedException or OperationCanceledException or HttpRequestException) { }
    var pending = await db.Outbox.CountAsync(item => item.SentAt == null && item.DueAt <= now, ct);
    var deadLetters = await db.Transactions.CountAsync(t => t.Status == TransactionStatus.DeadLettered, ct);
    return new { status, heartbeat, dueOutbox = pending, deadLetters };
}).RequireAuthorization("admin");
api.MapGet("/assistant/status", (IAssistant assistant) => assistant.Availability());
api.MapGet("/partners", (SyncDb db, PartnerAccess access, CancellationToken ct) => access.Partners(db).AsNoTracking().OrderBy(p => p.Name).ToListAsync(ct));
api.MapGet("/partners/{id:guid}", async (Guid id, SyncDb db, PartnerAccess access, CancellationToken ct) =>
    await access.Partners(db).FirstOrDefaultAsync(p => p.Id == id, ct) is { } partner ? Results.Ok(partner) : Results.NotFound());
api.MapPost("/partners", async (PartnerInput input, SyncDb db, Pipeline pipeline, ClaimsPrincipal user, CancellationToken ct) =>
{
    var partner = new TradingPartner();
    input.Apply(partner);
    db.Partners.Add(partner);
    pipeline.Audit(partner.Id, Actor(user), "Partner created");
    await db.SaveChangesAsync(ct);
    return Results.Created($"/api/partners/{partner.Id}", partner);
}).RequireAuthorization("admin");
api.MapPut("/partners/{id:guid}", async (Guid id, PartnerInput input, SyncDb db, Pipeline pipeline, ClaimsPrincipal user, CancellationToken ct) =>
{
    var partner = await db.Partners.FindAsync([id], ct);
    if (partner is null) return Results.NotFound();
    input.Apply(partner);
    pipeline.Audit(id, Actor(user), "Partner updated");
    await db.SaveChangesAsync(ct);
    return Results.Ok(partner);
}).RequireAuthorization("admin");
api.MapGet("/partners/{id:guid}/guide", async (Guid id, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    var partner = await access.Partners(db).FirstOrDefaultAsync(p => p.Id == id, ct);
    if (partner is null) return Results.NotFound();
    var mappings = await db.Mappings.AsNoTracking().Where(m => m.PartnerId == id && m.Active).ToListAsync(ct);
    var guide = new StringBuilder($"# {partner.Name} integration guide\n\nPartner code {partner.Code}\n\nProtocol {partner.Protocol}\n\n" +
        $"Documents {string.Join(", ", partner.DocumentTypes)}\n\n" +
        $"Input {partner.InputFormat?.ToString() ?? "auto-detect"}, output {partner.OutputFormat}\n\n" +
        $"REST endpoint POST /api/transactions/ingest\n\nPayload limit 1 MiB UTF-8\n\n");
    foreach (var type in partner.DocumentTypes)
        guide.AppendLine($"Required for {type} — {string.Join(", ", Mapping.Required[type].Concat(partner.RequiredFields).Distinct())}");
    foreach (var mapping in mappings)
        guide.AppendLine($"\n## {mapping.Type} / {mapping.Format}\n\n```json\n{mapping.Rules}\n```");
    return Results.File(Encoding.UTF8.GetBytes(guide.ToString()), "text/markdown", $"{partner.Code}-guide.md");
});

api.MapPost("/transactions/ingest", async (IngestInput input, Pipeline pipeline, ClaimsPrincipal user, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    if (!Enum.IsDefined(input.Type) || input.Content is null) return Results.BadRequest();
    if (input.Test && !user.IsInRole("Administrator")) return Results.Forbid();
    if (!await access.Partners(db).AnyAsync(p => p.Id == input.PartnerId, ct)) return Results.NotFound();
    var result = await pipeline.Ingest(input.PartnerId, input.Type, Encoding.UTF8.GetBytes(input.Content), Actor(user), ct, input.Test);
    return Results.Accepted($"/api/transactions/{result.Id}", result);
});
api.MapPost("/transactions/upload", async (HttpRequest request, Pipeline pipeline, ClaimsPrincipal user, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    if (!request.HasFormContentType) return Results.BadRequest();
    var form = await request.ReadFormAsync(ct);
    if (!Guid.TryParse(form["partnerId"], out var partner) || !Enum.TryParse<DocumentType>(form["type"], true, out var type) ||
        !Enum.IsDefined(type) || form.Files.GetFile("file") is not { } file) return Results.BadRequest();
    if (file.Length is 0 or > Documents.MaxBytes) throw new DocumentException("file.size", "file", "Upload a file up to 1 MiB.");
    using var stream = new MemoryStream();
    await file.CopyToAsync(stream, ct);
    if (!await access.Partners(db).AnyAsync(p => p.Id == partner, ct)) return Results.NotFound();
    var result = await pipeline.Ingest(partner, type, stream.ToArray(), Actor(user), ct);
    return Results.Accepted($"/api/transactions/{result.Id}", result);
});
api.MapGet("/transactions", async (string? search, Guid? partnerId, DocumentType? type, TransactionStatus? status,
    DateTimeOffset? from, DateTimeOffset? to, bool? oldest, bool? failedOnly, int? page, int? size, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    var query = access.Transactions(db).AsNoTracking();
    if (!string.IsNullOrWhiteSpace(search))
        query = Guid.TryParse(search, out var id) ? query.Where(t => t.Id == id) :
            query.Where(t => t.BusinessId != null && t.BusinessId.Contains(search));
    if (partnerId is { } partner) query = query.Where(t => t.PartnerId == partner);
    if (type is { } document) query = query.Where(t => t.Type == document);
    if (status is { } state) query = query.Where(t => t.Status == state);
    if (failedOnly == true) query = query.Where(t => t.Status == TransactionStatus.ValidationFailed ||
        t.Status == TransactionStatus.Failed || t.Status == TransactionStatus.DeadLettered ||
        t.Status == TransactionStatus.AwaitingMappingApproval);
    if (from is { } since) query = query.Where(t => t.CreatedAt >= since);
    if (to is { } until) query = query.Where(t => t.CreatedAt < until);
    var index = Math.Clamp(page ?? 1, 1, 100000);
    var limit = Math.Clamp(size ?? 25, 1, 100);
    var ordered = oldest == true ? query.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id) :
        query.OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Id);
    var rows = await ordered.Skip((index - 1) * limit).Take(limit).Join(db.Partners, t => t.PartnerId, p => p.Id,
        (t, p) => new { t.Id, t.PartnerId, Partner = p.Name, PartnerCode = p.Code, t.Type, t.Format, t.Status, t.BusinessId, t.CreatedAt, t.Attempts, t.IsTest }).ToListAsync(ct);
    return new { total = await query.CountAsync(ct), page = index, size = limit, items = rows };
});
api.MapGet("/transactions/{id:guid}", async (Guid id, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    var transaction = await access.Transactions(db).AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, ct);
    if (transaction is null) return Results.NotFound();
    var attempts = await db.Attempts.AsNoTracking().Where(a => a.TransactionId == id).OrderBy(a => a.StartedAt).ToListAsync(ct);
    var diagnoses = await db.Diagnoses.AsNoTracking().Where(d => d.TransactionId == id).OrderByDescending(d => d.CreatedAt)
        .Take(20).ToListAsync(ct);
    var timeline = await db.Audit.AsNoTracking().Where(a => a.SubjectId == id).OrderBy(a => a.CreatedAt).ToListAsync(ct);
    var order = await RelatedOrder(access.Transactions(db), transaction, ct);
    var advisories = new List<string>();
    if (timeline.Any(eventRow => eventRow.Action == Pipeline.DuplicateReceipt)) advisories.Add("transaction.duplicate");
    if (transaction.RelatedOrderId is not null && order is null) advisories.Add("relationship.invalid");
    var partner = await access.Partners(db).Where(p => p.Id == transaction.PartnerId).Select(p => new { p.Name, p.Code }).SingleOrDefaultAsync(ct);
    return Results.Ok(new { transaction, partner, attempts, diagnoses, timeline, order, advisories, correlationId = id,
        issues = JsonSerializer.Deserialize<ValidationIssue[]>(transaction.Errors ?? "[]", Documents.Json) });
});
api.MapGet("/transactions/{id:guid}/payload", async (Guid id, string? kind, bool? download, SyncDb db, PayloadStore blobs, PartnerAccess access, CancellationToken ct) =>
{
    var t = await access.Transactions(db).FirstOrDefaultAsync(t => t.Id == id, ct);
    var path = kind switch { "canonical" => t?.Canonical, "outbound" => t?.Outbound, null or "original" => t?.Original, _ => null };
    if (path is null) return Results.NotFound();
    var bytes = await blobs.Get(path, ct);
    return download == true ? Results.File(bytes, "application/octet-stream", $"{id}-{kind ?? "original"}.txt") :
        Results.Text(Encoding.UTF8.GetString(bytes), "text/plain; charset=utf-8");
});
api.MapPost("/transactions/{id:guid}/generate-x12", async (Guid id, X12OutboundOptions options,
    SyncDb db, PartnerAccess access, PayloadStore blobs, CancellationToken ct) =>
{
    var transaction = await access.Transactions(db).AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);
    if (transaction?.Canonical is not { } canonical) return Results.NotFound();
    var json = Documents.Parse(Documents.Text(await blobs.Get(canonical, ct)), Format.Json, transaction.Type);
    var output = X12Outbound.Generate(json, transaction.Type, options);
    return Results.File(Encoding.ASCII.GetBytes(output), "application/edi-x12", $"{id:N}.edi");
});
api.MapPost("/transactions/{id:guid}/retry", async (Guid id, SyncDb db, Pipeline pipeline, ClaimsPrincipal user, PartnerAccess access, CancellationToken ct) =>
{
    var transaction = await access.Transactions(db).FirstOrDefaultAsync(t => t.Id == id, ct);
    if (transaction is null) return Results.NotFound();
    pipeline.Replay(transaction, Actor(user));
    await db.SaveChangesAsync(ct);
    return Results.Accepted($"/api/transactions/{id}", new { id });
});
api.MapPost("/transactions/{id:guid}/diagnose", async (Guid id, SyncDb db, IAssistant assistant, Pipeline pipeline,
    ClaimsPrincipal user, PartnerAccess access, CancellationToken ct) =>
{
    var transaction = await access.Transactions(db).FirstOrDefaultAsync(t => t.Id == id, ct);
    if (transaction is null) return Results.NotFound();
    var operationalFailure = transaction.Status is TransactionStatus.ValidationFailed or TransactionStatus.Failed or
        TransactionStatus.DeadLettered or TransactionStatus.AwaitingMappingApproval;
    var advisoryCodes = new List<string>();
    if (!operationalFailure)
    {
        if (await db.Audit.AnyAsync(row => row.SubjectId == id && row.Action == Pipeline.DuplicateReceipt, ct))
            advisoryCodes.Add("transaction.duplicate");
        if (transaction.RelatedOrderId is not null && await RelatedOrder(access.Transactions(db), transaction, ct) is null)
            advisoryCodes.Add("relationship.invalid");
        if (advisoryCodes.Count == 0)
            return Results.Conflict(new { message = "Diagnosis requires a failed transaction or a recorded document advisory." });
    }
    var issues = JsonSerializer.Deserialize<ValidationIssue[]>(transaction.Errors ?? "[]", Documents.Json)!;
    var codes = issues.Select(issue => issue.Code == "x12.invalid" && issue.Field == "SE01" ? "x12.segment_count" : issue.Code)
        .Concat(advisoryCodes)
        .Concat(transaction.DeliveryErrorCode is { } deliveryCode ? [deliveryCode] : [])
        .Distinct().Take(30).ToArray();
    if (codes.Length == 0)
        codes = [transaction.Status == TransactionStatus.AwaitingMappingApproval ? "mapping.awaiting_approval" : "processing.failed"];
    var events = await db.Attempts.Where(a => a.TransactionId == id).OrderByDescending(a => a.StartedAt)
        .Take(8).Select(a => a.Outcome).ToArrayAsync(ct);
    var operations = Array.Empty<string>();
    if (transaction.MappingId is { } mappingId)
    {
        var ruleJson = await db.Mappings.Where(m => m.Id == mappingId && m.PartnerId == transaction.PartnerId)
            .Select(m => m.Rules).SingleOrDefaultAsync(ct);
        if (ruleJson is not null)
            operations = (JsonSerializer.Deserialize<MappingRule[]>(ruleJson, Documents.Json) ?? [])
                .Select(rule => rule.Operation).Where(Mapping.Operations.Contains).Distinct().ToArray();
    }
    var context = new DiagnosisContext(codes, transaction.Type, transaction.Status, transaction.Format,
        events, operations, transaction.DeliveryDeadLetterFrom != null);
    var selectedProvider = operationalFailure ? assistant.Availability().ConfiguredProvider : "Rule-based";
    var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        revision = 1, context, transaction.MappingId, transaction.Generation, transaction.DeliveryAttempts,
        updated = transaction.UpdatedAt, provider = selectedProvider,
        model = app.Configuration["AI:Model"]
    }, Documents.Json)));
    var recent = DateTimeOffset.UtcNow.AddMinutes(-10);
    var prior = await db.Diagnoses.Where(row => row.TransactionId == id && row.CreatedAt >= recent)
        .OrderByDescending(row => row.CreatedAt).Select(row => row.Result).FirstOrDefaultAsync(ct);
    if (prior is not null && JsonSerializer.Deserialize<Diagnosis>(prior, Documents.Json) is { } cached &&
        cached.ContextFingerprint == fingerprint && cached.Provider == selectedProvider)
        return Results.Ok(cached with { ContextFingerprint = null });
    var diagnosis = (operationalFailure
        ? await assistant.Diagnose(context, ct)
        : DiagnosisRules.Diagnose(context, "This advisory is based on deterministic transaction evidence.")) with { ContextFingerprint = fingerprint };
    db.Diagnoses.Add(new AiDiagnosis { TransactionId = id, Provider = diagnosis.Provider, Result = JsonSerializer.Serialize(diagnosis, Documents.Json) });
    pipeline.Audit(id, Actor(user), "Diagnosis requested");
    await db.SaveChangesAsync(ct);
    return Results.Ok(diagnosis with { ContextFingerprint = null });
});

api.MapGet("/mappings", async (Guid? partnerId, SyncDb db, PartnerAccess access, CancellationToken ct) =>
    await access.Mappings(db).AsNoTracking().Where(m => partnerId == null || m.PartnerId == partnerId)
        .OrderByDescending(m => m.CreatedAt).Take(100).ToListAsync(ct));
api.MapPost("/mappings/suggest", async (SampleInput input, IAssistant assistant, PartnerAccess access, SyncDb db, CancellationToken ct) =>
{
    if (input.PartnerId is { } partnerId && !await access.Partners(db).AnyAsync(p => p.Id == partnerId, ct))
        return Results.NotFound();
    var parsed = input.Parse();
    var profiles = SchemaMapping.Describe(parsed.Document);
    var recommendation = parsed.Format == Format.X12
        ? SchemaMapping.Suggest(profiles, input.Type) with
        {
            FallbackReason = "X12 was decoded locally using the supported canonical profile. Runtime X12 processing uses that parser."
        }
        : await assistant.Suggest(profiles, input.Type, ct);
    return Results.Ok(new { format = parsed.Format, fields = profiles.Select(field => field.Path), profiles,
        targets = Mapping.Targets(input.Type), required = Mapping.Required[input.Type], suggestion = recommendation });
});
api.MapPost("/mappings/preview", (PreviewInput input) =>
{
    var sample = new SampleInput(input.Type, input.Content).Parse();
    Mapping.Check(input.Type, input.Rules ?? [], Mapping.Schema(sample.Document));
    return Results.Ok(Mapping.Apply(sample.Document, input.Type, input.Rules!));
});
api.MapGet("/mappings/{id:guid}/history", async (Guid id, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    if (!await access.Mappings(db).AnyAsync(m => m.Id == id, ct)) return Results.NotFound();
    return Results.Ok(await db.Audit.AsNoTracking().Where(a => a.SubjectId == id).OrderByDescending(a => a.CreatedAt).ToListAsync(ct));
});
api.MapPost("/mappings", async (DraftInput input, SyncDb db, Pipeline pipeline, ClaimsPrincipal user, PartnerAccess access, CancellationToken ct) =>
{
    if (!Enum.IsDefined(input.Type) || !Enum.IsDefined(input.Format)) return Results.BadRequest();
    var partner = await access.Partners(db).FirstOrDefaultAsync(p => p.Id == input.PartnerId, ct);
    if (partner is null) return Results.NotFound();
    if (!partner.DocumentTypes.Contains(input.Type) || input.Format == Format.X12 ||
        (partner.InputFormat is { } expected && expected != input.Format))
        throw new DocumentException("mapping.partner", "format", "Choose an enabled non-X12 input format and document type.");
    Mapping.Check(input.Type, input.Rules ?? []);
    if (input.Assisted && input.Content is null)
        throw new DocumentException("mapping.sample", "content", "An assisted draft requires the original sample for server-side validation.");
    if (input.Content is not null)
    {
        var sample = new SampleInput(input.Type, input.Content).Parse();
        if (sample.Format != input.Format)
            throw new DocumentException("mapping.sample", "format", "The sample format must match the draft format.");
        Mapping.CheckApproval(input.Type, input.Rules!);
        Mapping.Check(input.Type, input.Rules!, Mapping.Schema(sample.Document));
        _ = Mapping.Apply(sample.Document, input.Type, input.Rules!);
    }
    var draft = new MappingVersion
    {
        PartnerId = input.PartnerId, Type = input.Type, Format = input.Format, Rules = JsonSerializer.Serialize(input.Rules, Documents.Json)
    };
    db.Mappings.Add(draft);
    pipeline.Audit(draft.Id, Actor(user), input.Assisted ? "Assisted mapping draft created after sample validation" : "Mapping draft created");
    await db.SaveChangesAsync(ct);
    return Results.Created($"/api/mappings/{draft.Id}", draft);
});
api.MapPost("/mappings/{id:guid}/{decision:regex(^(approve|reject|rollback)$)}", async (Guid id, string decision, SyncDb db,
    Pipeline pipeline, ClaimsPrincipal user, CancellationToken ct) =>
{
    decision = decision.ToLowerInvariant();
    await using var atomic = await db.Database.BeginTransactionAsync(ct);
    var version = await db.Mappings.FindAsync([id], ct);
    if (version is null) return Results.NotFound();
    if (version.State != (decision == "rollback" ? "Approved" : "Draft")) return Results.Conflict();
    if (decision == "reject") version.State = "Rejected";
    else
    {
        Mapping.CheckApproval(version.Type, JsonSerializer.Deserialize<MappingRule[]>(version.Rules, Documents.Json)!);
        await db.Mappings.Where(m => m.PartnerId == version.PartnerId && m.Type == version.Type &&
            m.Format == version.Format && m.Active && m.Id != id)
            .ExecuteUpdateAsync(set => set.SetProperty(m => m.Active, false), ct);
        version.State = "Approved";
        version.Active = true;
    }
    pipeline.Audit(id, Actor(user), $"Mapping {decision}");
    await db.SaveChangesAsync(ct);
    await atomic.CommitAsync(ct);
    return Results.Ok(version);
}).RequireAuthorization("admin");

api.MapGet("/dashboard/summary", async (int? days, Guid? partnerId, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    var visible = DashboardTransactions(access.Transactions(db), days, partnerId);
    var partners = access.Partners(db);
    if (partnerId is { } partner) partners = partners.Where(p => p.Id == partner);
    var states = await visible.GroupBy(t => t.Status)
        .Select(g => new
        {
            status = g.Key, count = g.Count(),
            deliveryFailures = g.Count(t => t.DeliveryErrorCode != null),
            measured = g.Count(t => t.ProcessingMs != null),
            processingMs = g.Sum(t => (double?)t.ProcessingMs) ?? 0
        }).ToListAsync(ct);
    var partnerCounts = await partners.GroupBy(_ => 1).Select(group => new
    {
        demo = group.Count(p => p.Code.StartsWith("DEMO-")),
        active = group.Count(p => p.Active)
    }).SingleOrDefaultAsync(ct);
    var total = states.Sum(s => s.count);
    var successful = states.Where(s => s.status is TransactionStatus.Processed or TransactionStatus.Delivered).Sum(s => s.count);
    var failed = states.Where(s => s.status is TransactionStatus.Failed or TransactionStatus.ValidationFailed or
        TransactionStatus.DeadLettered).Sum(s => s.count);
    var latencySamples = states.Sum(s => s.measured);
    return new
    {
        total, successful, failed, pending = total - successful - failed,
        demoPartners = partnerCounts?.demo ?? 0,
        successRate = successful + failed == 0 ? 0 : Math.Round(successful * 100m / (successful + failed), 1),
        activePartners = partnerCounts?.active ?? 0,
        deliveryFailures = states.Sum(s => s.deliveryFailures),
        averageLatency = latencySamples == 0 ? 0 : states.Sum(s => s.processingMs) / latencySamples,
        retries = await db.Attempts.CountAsync(a => a.Number > 1 && visible.Any(t => t.Id == a.TransactionId), ct),
        awaitingApproval = states.FirstOrDefault(s => s.status == TransactionStatus.AwaitingMappingApproval)?.count ?? 0
    };
});
api.MapGet("/dashboard/trends", async (int? days, Guid? partnerId, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    var visible = DashboardTransactions(access.Transactions(db), days ?? 30, partnerId);
    var trends = await visible.GroupBy(t => new { t.CreatedAt.Date, t.Status })
        .Select(g => new { date = g.Key.Date, status = g.Key.Status, count = g.Count() }).OrderBy(g => g.date).ToListAsync(ct);
    var breakdown = DashboardTransactions(access.Transactions(db), days, partnerId);
    var documents = await breakdown.GroupBy(t => t.Type).Select(g => new { type = g.Key, count = g.Count() }).ToListAsync(ct);
    var partners = await breakdown.GroupBy(t => t.PartnerId).Select(g => new { id = g.Key, count = g.Count() })
        .Join(db.Partners, g => g.id, p => p.Id, (g, p) => new { p.Id, p.Name, p.Code, g.count }).OrderByDescending(g => g.count).ThenBy(g => g.Name).Take(10).ToListAsync(ct);
    return new { trends, documents, partners };
});
api.MapGet("/dashboard/partner-counts", async (SyncDb db, PartnerAccess access, CancellationToken ct) =>
    new { partners = await access.Transactions(db).GroupBy(t => t.PartnerId)
        .Select(g => new { id = g.Key, count = g.Count() }).ToListAsync(ct) });

api.MapGet("/audit-events", (int? page, string? search, string? category, SyncDb db, PartnerAccess access, CancellationToken ct) =>
{
    var partners = access.Partners(db);
    var transactions = access.Transactions(db);
    var mappings = access.Mappings(db);
    var query = from entry in access.Audit(db).AsNoTracking()
        join transaction in transactions on entry.SubjectId equals transaction.Id into transactionMatches
        from transaction in transactionMatches.DefaultIfEmpty()
        join mapping in mappings on entry.SubjectId equals mapping.Id into mappingMatches
        from mapping in mappingMatches.DefaultIfEmpty()
        let partnerId = transaction != null ? transaction.PartnerId : mapping != null ? mapping.PartnerId : entry.SubjectId
        join partner in partners on partnerId equals partner.Id into partnerMatches
        from partner in partnerMatches.DefaultIfEmpty()
        select new
        {
            entry.Id, entry.SubjectId, entry.Actor, entry.Action, entry.CreatedAt,
            transactionId = transaction == null ? (Guid?)null : transaction.Id,
            partner = partner == null ? null : partner.Name,
            category = transaction != null ? "Transaction" : mapping != null ? "Mapping" : partner != null ? "Partner" : "System"
        };
    if (!string.IsNullOrWhiteSpace(category)) query = query.Where(row => row.category == category);
    if (!string.IsNullOrWhiteSpace(search))
    {
        var term = search.Trim();
        query = Guid.TryParse(term, out var id) ? query.Where(row => row.SubjectId == id) :
            query.Where(row => row.Action.Contains(term) || row.Actor.Contains(term) ||
                (row.partner != null && row.partner.Contains(term)));
    }
    return query.OrderByDescending(row => row.Id).Skip((Math.Clamp(page ?? 1, 1, 100000) - 1) * 50).Take(50).ToListAsync(ct);
});
app.Run();

static Task<Guid?> RelatedOrder(IQueryable<IntegrationTransaction> visible, IntegrationTransaction transaction, CancellationToken ct) =>
    transaction.RelatedOrderId is null ? Task.FromResult<Guid?>(null) : visible.AsNoTracking()
        .Where(t => t.Type == DocumentType.PurchaseOrder && t.BusinessId == transaction.RelatedOrderId &&
            t.Canonical != null && t.IsTest == transaction.IsTest && t.PartnerId == transaction.PartnerId)
        .OrderByDescending(t => t.CreatedAt).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);

static IQueryable<IntegrationTransaction> DashboardTransactions(IQueryable<IntegrationTransaction> visible, int? days, Guid? partnerId)
{
    if (days is { } count)
    {
        var start = DateTimeOffset.UtcNow.Date.AddDays(1 - Math.Clamp(count, 1, 90));
        visible = visible.Where(t => t.CreatedAt >= new DateTimeOffset(start, TimeSpan.Zero));
    }
    return partnerId is { } partner ? visible.Where(t => t.PartnerId == partner) : visible;
}

static string Actor(ClaimsPrincipal user) => user.Identity?.Name ?? "unknown";

record Login(string? Username, string? Password);
record IngestInput(Guid PartnerId, DocumentType Type, string? Content, bool Test);
record DraftInput(Guid PartnerId, DocumentType Type, Format Format, MappingRule[]? Rules, string? Content = null, bool Assisted = false);
record PreviewInput(DocumentType Type, string? Content, MappingRule[]? Rules);
record SampleInput(DocumentType Type, string? Content, Guid? PartnerId = null)
{
    public (Format Format, System.Text.Json.Nodes.JsonObject Document) Parse()
    {
        if (!Enum.IsDefined(Type)) throw new DocumentException("document.type", "type", "Choose a supported document type.");
        var text = Documents.Text(Encoding.UTF8.GetBytes(Content ?? ""));
        var format = Documents.Detect(text);
        return (format, Documents.Parse(text, format, Type));
    }
}

record PartnerInput(string? Name, string? Code, PartnerType Type, string? Contact, bool Active,
    DocumentType[]? DocumentTypes, Format? InputFormat, Format OutputFormat, Protocol Protocol, string? EndpointKey,
    string[]? RequiredFields)
{
    public void Apply(TradingPartner partner)
    {
        var code = Code?.Trim().ToUpperInvariant();
        var requiredFields = (RequiredFields ?? []).Select(field => field?.Trim()).OfType<string>()
            .Where(field => field.Length > 0).Distinct().ToArray();
        if (Name?.Trim() is not { Length: > 0 and <= 120 } name || code is not { Length: > 0 and <= 40 } ||
            code.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') || Contact?.Length > 160 ||
            !Enum.IsDefined(Type) || !Enum.IsDefined(Protocol) || !Enum.IsDefined(OutputFormat) ||
            OutputFormat == Format.X12 || (InputFormat is { } format && !Enum.IsDefined(format)) ||
            DocumentTypes is not { Length: > 0 and <= 4 } || DocumentTypes.Any(type => !Enum.IsDefined(type)) ||
            (Protocol == Protocol.Sftp && (EndpointKey is not { Length: > 0 and <= 40 } || !EndpointKey.All(char.IsAsciiLetterOrDigit))) ||
            requiredFields.Any(field => !DocumentTypes.SelectMany(Mapping.Targets).Contains(field)))
            throw new DocumentException("partner.invalid", "", "Check name, code, document types, formats, required fields, and SFTP profile.");
        partner.Name = name;
        partner.Code = code;
        partner.Type = Type;
        partner.Contact = Contact ?? "";
        partner.Active = Active;
        partner.DocumentTypes = DocumentTypes.Distinct().ToArray();
        partner.InputFormat = InputFormat;
        partner.OutputFormat = OutputFormat;
        partner.Protocol = Protocol;
        partner.EndpointKey = Protocol == Protocol.Sftp ? EndpointKey : null;
        partner.RequiredFields = requiredFields;
        partner.UpdatedAt = DateTimeOffset.UtcNow;
    }
}

public partial class Program;
