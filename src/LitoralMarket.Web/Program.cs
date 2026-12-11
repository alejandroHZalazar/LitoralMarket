using LitoralMarket.Application.Interfaces;
using LitoralMarket.Infrastructure.Data;
using LitoralMarket.Infrastructure.Repositories;
using LitoralMarket.Infrastructure.Services;

using LitoralMarket.Web.Middleware;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;

var builder = WebApplication.CreateBuilder(args);

// ── Detrás de un reverse proxy (Railway, Heroku, etc.) ─────────────────
// Railway termina SSL en el edge y reenvía HTTP al contenedor.
// Sin esto, Request.IsHttps == false y UseHttpsRedirection() entra en loop.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor
                             | ForwardedHeaders.XForwardedProto
                             | ForwardedHeaders.XForwardedHost;
    // Aceptar headers desde cualquier proxy (Railway no expone una IP fija)
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});

// EF Core + MySQL
var connString    = builder.Configuration.GetConnectionString("Default");
var serverVersion = ServerVersion.AutoDetect(connString);

// Factory: crea DbContext independientes para ejecutar lecturas en paralelo.
// El DbContext scoped NO es thread-safe, así que las consultas concurrentes
// necesitan cada una su propio contexto (una conexión distinta del pool).
builder.Services.AddDbContextFactory<AppDbContext>(options =>
    options.UseMySql(connString, serverVersion));

// Contexto scoped (uso normal en repos/servicios) derivado de la misma factory.
// Se registra explícitamente para evitar el conflicto de lifetime de
// DbContextOptions que surge al combinar AddDbContext + AddDbContextFactory.
builder.Services.AddScoped<AppDbContext>(sp =>
    sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

// ── Data Protection: claves persistidas en la BD ───────────────────────
// CRÍTICO en Railway/contenedores: sin esto, cada arranque (y cada réplica)
// genera claves efímeras distintas, y la cookie de autenticación y el token
// antiforgery encriptados por una instancia no los puede desencriptar otra →
// el login "no funciona" en producción (rebota sin mostrar error) aunque
// funcione en local. Guardar las claves en MySQL las comparte entre todas las
// instancias y las hace sobrevivir a los redeploys.
// SetApplicationName fija el discriminador para que todas las instancias usen
// el mismo anillo de claves.
builder.Services.AddDataProtection()
    .PersistKeysToDbContext<AppDbContext>()
    .SetApplicationName("LitoralMarket");

// Autenticación por cookies
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/login";
        options.LogoutPath = "/logout";
        options.AccessDeniedPath = "/error";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Cookie.HttpOnly = true;
        // Lax (no Strict): Strict en Safari iOS + ITP rompe POSTs de login y callbacks
        // cross-site (ej. retorno desde MercadoPago OAuth). Lax sigue siendo seguro
        // contra CSRF en POSTs cross-site — solo permite la cookie en navegaciones GET top-level.
        options.Cookie.SameSite = SameSiteMode.Lax;
        // SameAsRequest: en HTTPS marca Secure, en HTTP no. Esto evita que en
        // Railway (que reenvía HTTP al contenedor) las cookies queden bloqueadas.
        // Con ForwardedHeaders activo, Request.IsHttps refleja correctamente el TLS del edge.
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.Cookie.Name = "litoral_auth";
    });

// Rate limiting (built-in .NET 7+)
// Política "login" (aplicada a Login.cshtml.cs): protege contra fuerza bruta, así que
// solo cuenta los INTENTOS de login (POST) y lleva un contador POR IP de cliente.
// Antes era un único contador global compartido por todos los visitantes y que también
// contaba los GET: en modo Credenciales cada link protegido del navbar redirige a
// /login, y el prefetch por hover (prefetch.js) más los clics/recargas agotaban los 5
// permisos por minuto → 429 en GET /login para cualquiera, y persistía al recargar.
var loginMaxRequests  = builder.Configuration.GetValue("RateLimiting:LoginMaxRequests", 5);
var loginWindowSegundos = builder.Configuration.GetValue("RateLimiting:LoginWindowSeconds", 60);
var registroMaxRequests    = builder.Configuration.GetValue("RateLimiting:RegistroMaxRequests", 5);
var registroWindowSegundos = builder.Configuration.GetValue("RateLimiting:RegistroWindowSeconds", 600);
var cambioPasswordMaxRequests    = builder.Configuration.GetValue("RateLimiting:CambioPasswordMaxRequests", 10);
var cambioPasswordWindowSegundos = builder.Configuration.GetValue("RateLimiting:CambioPasswordWindowSeconds", 600);
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("login", httpContext =>
    {
        // Ver la pantalla de login (GET, redirecciones, prefetch) no es un intento de acceso.
        if (!HttpMethods.IsPost(httpContext.Request.Method))
            return RateLimitPartition.GetNoLimiter("login-no-post");

        // ForwardedHeaders (arriba) ya resolvió la IP real detrás del proxy de Railway.
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "desconocida";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit          = loginMaxRequests,
            Window               = TimeSpan.FromSeconds(loginWindowSegundos),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit           = 0
        });
    });
    // "registro": endpoint anónimo que dispara un email a los admins (RegistroController).
    // Por IP, para que nadie pueda usarlo para inundar de mails a la administración.
    options.AddPolicy("registro", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "desconocida";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit          = registroMaxRequests,
            Window               = TimeSpan.FromSeconds(registroWindowSegundos),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit           = 0
        });
    });
    // "cambiarPassword" (CuentaController): frena la fuerza bruta de la contraseña actual.
    // Por IP: UseRateLimiter corre antes que UseAuthentication, así que acá todavía no
    // hay usuario identificado.
    options.AddPolicy("cambiarPassword", httpContext =>
    {
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "desconocida";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit          = cambioPasswordMaxRequests,
            Window               = TimeSpan.FromSeconds(cambioPasswordWindowSegundos),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit           = 0
        });
    });
    // "claveParametros" (Admin/Parametros/Acceso): frena la fuerza bruta de la clave. Solo cuenta los intentos (POST).
    options.AddPolicy("claveParametros", httpContext =>
    {
        if (!HttpMethods.IsPost(httpContext.Request.Method))
            return RateLimitPartition.GetNoLimiter("clave-parametros-no-post");

        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "desconocida";
        return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit          = 5,
            Window               = TimeSpan.FromSeconds(60),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit           = 0
        });
    });
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
});

// Sesión
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromHours(2);
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.Cookie.IsEssential = true;
    options.Cookie.Name = "litoral_session";
});

// Antiforgery — config explícita (sino hereda defaults con SameSite=Strict
// que rompe POST de formularios en Safari iOS con ITP, generando 400 sin body
// que el browser interpreta como "descargar archivo Login").
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name        = "litoral_csrf";
    options.Cookie.HttpOnly    = true;
    options.Cookie.SameSite    = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
    options.Cookie.IsEssential = true;
    options.HeaderName         = "X-XSRF-TOKEN";
});

// Cache en memoria
builder.Services.AddMemoryCache();

// Razor Pages con antiforgery
builder.Services.AddRazorPages(options =>
{
    options.Conventions.ConfigureFilter(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());
});

// Web API Controllers (webhooks, etc.)
builder.Services.AddControllers();

// DI — Repositorios y Servicios
builder.Services.AddScoped<IProductoRepository, ProductoRepository>();
builder.Services.AddScoped<IProductoAdminService, ProductoAdminService>();
builder.Services.AddScoped<IAjusteStockService, AjusteStockService>();
builder.Services.AddScoped<IVarianteAdminService, VarianteAdminService>();
builder.Services.AddScoped<IPromocionesService, PromocionesService>();
builder.Services.AddScoped<IGeneradorCodigoBarrasService, GeneradorCodigoBarrasService>();
builder.Services.AddScoped<IPromocionCarruselService, PromocionCarruselService>();
builder.Services.AddScoped<IProductosInicioService, ProductosInicioService>();
builder.Services.AddScoped<IPedidoAdminService, PedidoAdminService>();
builder.Services.AddScoped<IProveedorAdminService, ProveedorAdminService>();
builder.Services.AddScoped<IRubroAdminService, RubroAdminService>();
builder.Services.AddScoped<IDireccionEntregaAdminService, DireccionEntregaAdminService>();
builder.Services.AddScoped<IProveedorRepository, ProveedorRepository>();
builder.Services.AddScoped<IDireccionEntregaRepository, DireccionEntregaRepository>();
builder.Services.AddScoped<IParametrosService, ParametrosService>();
builder.Services.AddScoped<IParametrosAdminService, ParametrosAdminService>();
builder.Services.AddScoped<IEstadisticasService, EstadisticasService>();
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddScoped<ICarritoService, CarritoService>();
builder.Services.AddScoped<IBloqueoCarrito, BloqueoCarrito>();
builder.Services.AddScoped<LitoralMarket.Web.Compra.CarritoActual>();
builder.Services.AddScoped<IVentaEcommerceService, VentaEcommerceService>();
builder.Services.AddScoped<IPedidoService, PedidoService>();
builder.Services.AddScoped<IPagoEcommerceService, PagoEcommerceService>();
builder.Services.AddScoped<IPdfPagoService, PdfPagoService>();
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddScoped<IMercadoPagoOAuthService, MercadoPagoOAuthService>();
builder.Services.AddScoped<IConciliacionTransferenciasService, ConciliacionTransferenciasService>();

// HttpClient para MercadoPago
// Timeout 60s: el endpoint oauth/token puede tardar en Railway por cold-start del container
// o latencia hacia los servidores de MP en Brasil.
builder.Services.AddHttpClient("MercadoPago", c =>
{
    c.Timeout = TimeSpan.FromSeconds(60);
    c.DefaultRequestHeaders.Add("User-Agent", "LitoralMarket/1.0 (.NET 8)");
});

// Poller de pagos MercadoPago — DESHABILITADO: reemplazado por webhooks
// Los webhooks se reciben en POST /api/mp-webhook (MpWebhookController).
// Para reactivar el poller como backup, descomentar la línea de abajo.
// builder.Services.AddHostedService<LitoralMarket.Infrastructure.Services.MercadoPagoPollerService>();

// Detección de transferencias entrantes de Mercado Pago (CVU/alias). Mercado Pago no tiene webhook
// documentado para transferencias, por eso se consulta periódicamente. Queda inactivo (solo mira un
// parámetro por minuto) mientras ecommerce/metodoPagoTransferenciaMP no valga '1'.
builder.Services.AddHostedService<LitoralMarket.Infrastructure.Services.TransferenciasMpPollerService>();

// HttpContextAccessor para acceder al context en servicios
builder.Services.AddHttpContextAccessor();

var app = builder.Build();

// CRÍTICO: ForwardedHeaders debe ir ANTES que cualquier middleware que mire
// Request.IsHttps o Request.Scheme (auth cookies, HttpsRedirection, etc.)
app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

// En Railway el TLS lo termina el proxy; no redirigimos HTTPS adentro del contenedor.
// En desarrollo local sí queremos forzar HTTPS.
if (app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// Archivos estáticos del wwwroot (CSS, JS, imágenes propias)
app.UseStaticFiles();

app.UseMiddleware<SecurityHeadersMiddleware>();

// Si una respuesta 400/500 quedara sin Content-Type (caso típico: antiforgery
// fallido en Safari iOS), forzar text/html para que el browser no la trate
// como descarga de archivo con el último segmento de la URL como nombre.
app.Use(async (ctx, next) =>
{
    await next();
    if (ctx.Response.StatusCode >= 400
        && string.IsNullOrEmpty(ctx.Response.ContentType))
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
    }
});

app.UseRouting();
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();

app.UseSession();

app.UseMiddleware<AccessModeMiddleware>();

// Cookie del carrito al cargar la página (evita carritos duplicados de invitados)
app.Use(LitoralMarket.Web.Compra.CookieInvitado.Middleware);
app.MapGet(LitoralMarket.Web.Compra.CookieInvitado.RutaIdentificar, () => Results.NoContent());

app.MapRazorPages();
app.MapControllers();

// Detección de MIME por magic bytes (fallback cuando no hay contentType guardado)
static string SniffMime(byte[] b) =>
      b.Length >= 2 && b[0] == 0xFF && b[1] == 0xD8 ? "image/jpeg"
    : b.Length >= 4 && b[0] == 0x89 && b[1] == 0x50 ? "image/png"
    : b.Length >= 3 && b[0] == 0x47 && b[1] == 0x49 ? "image/gif"
    : "image/webp";

// Imagen PRINCIPAL de un producto (tabla imagenesProductos; fallback al blob legacy
// Productos.imagen durante la transición). No carga blobs en listados: se pide por URL.
app.MapGet("/images/productos/{id:int}", async (int id, LitoralMarket.Infrastructure.Data.AppDbContext db,
    LitoralMarket.Application.Interfaces.IParametrosService parametros, HttpContext ctx) =>
{
    var img = await db.ImagenesProductos
        .Where(i => i.FkProducto == id && !i.Baja)
        .OrderByDescending(i => i.EsPrincipal).ThenBy(i => i.Orden).ThenBy(i => i.Id)
        .Select(i => new { i.Imagen, i.ContentType })
        .FirstOrDefaultAsync();

    if (img is { Imagen.Length: > 0 })
    {
        ctx.Response.Headers.CacheControl = "public, max-age=86400";
        return Results.File(img.Imagen, string.IsNullOrEmpty(img.ContentType) ? SniffMime(img.Imagen) : img.ContentType, enableRangeProcessing: false);
    }

    // No hay imagen activa en la tabla nueva. Si el producto YA está gestionado por
    // la tabla nueva (tiene filas, aunque de baja), NO se cae al blob legacy —
    // así una imagen borrada no "revive". El fallback legacy es solo para productos
    // nunca tocados por el sistema nuevo (transición).
    var gestionado = await db.ImagenesProductos.AnyAsync(i => i.FkProducto == id);
    if (gestionado) return await ImagenDeFichaAsync(id) ?? Results.NotFound();

    var legacy = await db.Productos.Where(p => p.Id == id).Select(p => p.Imagen).FirstOrDefaultAsync();
    if (legacy is null or { Length: 0 }) return await ImagenDeFichaAsync(id) ?? Results.NotFound();
    ctx.Response.Headers.CacheControl = "public, max-age=86400";
    return Results.File(legacy, SniffMime(legacy), enableRangeProcessing: false);

    // Variantes de producto (solo con ecommerce/HabilitarVariantesProducto = 1): una variante sin imagen propia
    // usa la de su ficha. Con el parametro apagado esta rama devuelve null sin consultar las tablas nuevas.
    async Task<IResult?> ImagenDeFichaAsync(int varianteId)
    {
        if (!await parametros.HabilitarVariantesProductoAsync()) return null;
        var fichaId = await db.ProductosVariantes.Where(x => x.FkProducto == varianteId)
            .Select(x => (int?)x.FkPrincipal).FirstOrDefaultAsync();
        return fichaId.HasValue ? Results.Redirect($"/images/productos/{fichaId.Value}") : null;
    }
});

// Imagen PUNTUAL por id (para galería del detalle y miniaturas del ABM).
app.MapGet("/images/productos/img/{imagenId:int}", async (int imagenId, LitoralMarket.Infrastructure.Data.AppDbContext db, HttpContext ctx) =>
{
    var img = await db.ImagenesProductos
        .Where(i => i.Id == imagenId && !i.Baja)
        .Select(i => new { i.Imagen, i.ContentType })
        .FirstOrDefaultAsync();

    if (img is null || img.Imagen is null or { Length: 0 }) return Results.NotFound();
    ctx.Response.Headers.CacheControl = "public, max-age=86400";
    return Results.File(img.Imagen, string.IsNullOrEmpty(img.ContentType) ? SniffMime(img.Imagen) : img.ContentType, enableRangeProcessing: false);
});

// Imagen de una promoción del carrusel. La URL lleva ?v=<versión> (cambia al reemplazar la imagen),
// así que la respuesta es válida "para siempre" bajo esa URL exacta (mismo criterio que /logo).
app.MapGet("/images/promociones/{id:int}", async (int id, IPromocionCarruselService promociones, HttpContext ctx) =>
{
    var img = await promociones.ObtenerImagenAsync(id);
    if (img is null) return Results.NotFound();
    ctx.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    return Results.File(img.Bytes, img.ContentType, enableRangeProcessing: false);
});

app.Run();
