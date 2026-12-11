using LitoralMarket.Application.Interfaces;

namespace LitoralMarket.Web.Compra;

/// <summary>
/// Resuelve el carrito de la solicitud actual. Toda operación que lo modifique debe hacerse así:
/// <c>await using var _ = await carritoActual.BloquearAsync(HttpContext);</c> y recién después pedir el pedido.
/// </summary>
public class CarritoActual
{
    private const string ClaveSesion = "PedidoId";

    private readonly ICarritoService _carrito;
    private readonly IBloqueoCarrito _bloqueo;

    public CarritoActual(ICarritoService carrito, IBloqueoCarrito bloqueo)
    {
        _carrito = carrito;
        _bloqueo = bloqueo;
    }

    public static int? ClienteId(HttpContext ctx) =>
        int.TryParse(ctx.User.FindFirst("clienteId")?.Value, out var id) ? id : null;

    public Task<IAsyncDisposable> BloquearAsync(HttpContext ctx)
    {
        var cliente = ClienteId(ctx);
        return _bloqueo.TomarAsync(cliente.HasValue ? $"c{cliente}" : $"g{CookieInvitado.ObtenerOCrear(ctx)}");
    }

    /// <summary>
    /// El pedido guardado en la sesión, solo si sigue siendo un borrador del usuario actual; si no, se olvida.
    /// No busca otro: para operaciones sobre lo que el usuario está viendo (cambiar cantidad, quitar, confirmar).
    /// </summary>
    public async Task<int?> DeLaSesionAsync(HttpContext ctx)
    {
        var pedidoId = ctx.Session.GetInt32(ClaveSesion);
        if (!pedidoId.HasValue) return null;

        var cliente = ClienteId(ctx);
        if (!await _carrito.EsCarritoVigenteAsync(pedidoId.Value, cliente))
        {
            ctx.Session.Remove(ClaveSesion);
            return null;
        }
        if (cliente.HasValue) await _carrito.AsignarClienteAsync(pedidoId.Value, cliente.Value);
        return pedidoId;
    }

    /// <summary>El de la sesión; si no hay, el borrador existente del usuario; si tampoco, uno nuevo.</summary>
    public async Task<int> ObtenerOCrearAsync(HttpContext ctx)
    {
        var pedidoId = await DeLaSesionAsync(ctx);
        if (pedidoId.HasValue) return pedidoId.Value;

        var cliente = ClienteId(ctx);
        var nuevo = await _carrito.ObtenerOCrearBorradorAsync(CookieInvitado.ObtenerOCrear(ctx), cliente);
        if (cliente.HasValue) await _carrito.AsignarClienteAsync(nuevo, cliente.Value);
        ctx.Session.SetInt32(ClaveSesion, nuevo);
        return nuevo;
    }
}
