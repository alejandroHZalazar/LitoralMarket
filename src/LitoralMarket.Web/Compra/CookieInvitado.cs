namespace LitoralMarket.Web.Compra;

/// <summary>Cookie "litoral_guest": identifica al navegador de un carrito (30 días).</summary>
public static class CookieInvitado
{
    public const string Nombre = "litoral_guest";

    /// <summary>Dirección sin contenido que usa la página para pedir la cookie cuando se llegó desde otro sitio.</summary>
    public const string RutaIdentificar = "/identificar";

    public static string? Leer(HttpContext ctx) =>
        ctx.Items[Nombre] as string
        ?? (ctx.Request.Cookies.TryGetValue(Nombre, out var t) && !string.IsNullOrEmpty(t) ? t : null);

    public static string ObtenerOCrear(HttpContext ctx)
    {
        var token = Leer(ctx);
        if (token is not null) return token;

        token = Guid.NewGuid().ToString();
        ctx.Response.Cookies.Append(Nombre, token, new CookieOptions
        {
            Expires = DateTimeOffset.UtcNow.AddDays(30),
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            IsEssential = true
        });
        ctx.Items[Nombre] = token;   // la misma para el resto de esta solicitud
        return token;
    }

    public static void Borrar(HttpContext ctx) => ctx.Response.Cookies.Delete(Nombre);

    /// <summary>
    /// Llegada desde otro sitio (un link de WhatsApp, Instagram, un buscador): el navegador NO envía las cookies
    /// SameSite=Strict, así que no se sabe si ya tiene una y no se debe pisar.
    /// </summary>
    public static bool VieneDeOtroSitio(HttpContext ctx) =>
        string.Equals(ctx.Request.Headers["Sec-Fetch-Site"], "cross-site", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Entrega la cookie al cargar una página, ANTES de que se agregue nada: así los "Agregar" simultáneos de un
    /// invitado comparten identificador.
    /// </summary>
    public static async Task Middleware(HttpContext ctx, RequestDelegate next)
    {
        if (HttpMethods.IsGet(ctx.Request.Method) && Leer(ctx) is null && !VieneDeOtroSitio(ctx)
            && (ctx.Request.Path.Equals(RutaIdentificar)
                || ctx.Request.Headers.Accept.ToString().Contains("text/html")))
        {
            ObtenerOCrear(ctx);
        }
        await next(ctx);
    }
}
