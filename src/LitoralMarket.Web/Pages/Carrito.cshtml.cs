using LitoralMarket.Application.DTOs;
using LitoralMarket.Application.Interfaces;
using LitoralMarket.Web.Compra;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace LitoralMarket.Web.Pages;

public class CarritoModel : PageModel
{
    private readonly ICarritoService _carrito;
    private readonly IParametrosService _parametros;

    private readonly CarritoActual _actual;

    public CarritoModel(ICarritoService carrito, IParametrosService parametros, CarritoActual actual)
    {
        _actual = actual;
        _carrito = carrito;
        _parametros = parametros;
    }

    public List<CarritoItemDto> Items         { get; private set; } = new();
    public List<string>         Eliminados    { get; private set; } = new();
    /// <summary>Líneas cuya cantidad se redujo al stock disponible (solo con ecommerce/LimitarCantidadPorStock = 1).</summary>
    public List<string>         Ajustados     { get; private set; } = new();
    public decimal              Total         { get; private set; }
    /// <summary>Lo que se deja de cobrar por promociones (solo con promociones/descuentos = 1; apagado es 0).</summary>
    public decimal              Ahorro        { get; private set; }
    public bool                 PreciosSinIva { get; private set; }

    public async Task OnGetAsync()
    {
        await using var bloqueo = await _actual.BloquearAsync(HttpContext);
        var pedidoId = await _actual.ObtenerOCrearAsync(HttpContext);

        // Sincronizar: refresca precios/costos y elimina sin stock (ya persiste el total)
        var sync = await _carrito.SincronizarCarritoAsync(pedidoId);
        Eliminados = sync.Eliminados;
        Ajustados  = sync.Ajustados;

        Items = await _carrito.ObtenerItemsAsync(pedidoId);
        // El total se calcula en memoria desde los items ya cargados: es la misma
        // suma de subtotales que el sync acaba de persistir, sin round-trips extra.
        Total  = Items.Sum(i => i.Subtotal);
        Ahorro = Items.Sum(i => i.PromoAhorro);
        ViewData["CarritoCount"] = Items.Count;

        // Solo visualización: no afecta precios/cálculos, solo si se muestra el aviso.
        PreciosSinIva = await _parametros.MostrarPreciosSinIvaAsync();
    }

    // POST estándar (fallback sin JS)
    public async Task<IActionResult> OnPostAgregarAsync(int productoId, decimal cantidad = 1)
    {
        try
        {
            await using var bloqueo = await _actual.BloquearAsync(HttpContext);
            var pedidoId = await _actual.ObtenerOCrearAsync(HttpContext);
            await _carrito.AgregarItemAsync(pedidoId, productoId, cantidad);
            TempData["Mensaje"] = "Producto agregado al carrito";
            return RedirectToPage("/Index");
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToPage("/Carrito");
        }
    }

    // POST vía AJAX — devuelve JSON
    public async Task<IActionResult> OnPostAgregarAjaxAsync(int productoId, decimal cantidad = 1)
    {
        try
        {
            await using var bloqueo = await _actual.BloquearAsync(HttpContext);
            var pedidoId = await _actual.ObtenerOCrearAsync(HttpContext);
            await _carrito.AgregarItemAsync(pedidoId, productoId, cantidad);
            var items = await _carrito.ObtenerItemsAsync(pedidoId);
            return new JsonResult(new { ok = true, cantidadCarrito = items.Count });
        }
        catch (Exception ex)
        {
            return new JsonResult(new { ok = false, mensaje = ex.Message })
            {
                StatusCode = StatusCodes.Status500InternalServerError
            };
        }
    }

    public async Task<IActionResult> OnPostQuitarAsync(long lineaId)
    {
        try
        {
            await using var bloqueo = await _actual.BloquearAsync(HttpContext);
            var pedidoId = await _actual.DeLaSesionAsync(HttpContext);
            if (pedidoId.HasValue)
                await _carrito.QuitarItemAsync(pedidoId.Value, lineaId);
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostActualizarCantidadAsync(long lineaId, decimal cantidad)
    {
        try
        {
            await using var bloqueo = await _actual.BloquearAsync(HttpContext);
            var pedidoId = await _actual.DeLaSesionAsync(HttpContext);
            if (pedidoId.HasValue)
                await _carrito.ActualizarCantidadAsync(pedidoId.Value, lineaId, cantidad);
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
        }
        return RedirectToPage();
    }
}
