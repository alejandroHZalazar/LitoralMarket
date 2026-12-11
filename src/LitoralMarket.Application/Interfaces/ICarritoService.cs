using LitoralMarket.Application.DTOs;

namespace LitoralMarket.Application.Interfaces;

public interface ICarritoService
{
    Task<int> ObtenerOCrearBorradorAsync(string guestToken, int? clienteId);

    /// <summary>
    /// Busca el pedido borrador existente del cliente/invitado sin crear uno nuevo.
    /// Null si no tiene ninguno. Pensado para mostrar el contador del carrito (header)
    /// en páginas que no deben generar un pedido vacío por el solo hecho de visitarlas.
    /// </summary>
    Task<int?> BuscarBorradorAsync(string guestToken, int? clienteId);

    /// <summary>
    /// true si el pedido sigue siendo un borrador de la tienda y no pertenece a otro cliente (para validar el número
    /// guardado en la sesión antes de usarlo).
    /// </summary>
    Task<bool> EsCarritoVigenteAsync(int pedidoId, int? clienteId);

    /// <summary>Un carrito armado como invitado pasa a ser del cliente que inició sesión.</summary>
    Task AsignarClienteAsync(int pedidoId, int clienteId);
    Task AgregarItemAsync(int pedidoId, int productoId, decimal cantidad);
    Task QuitarItemAsync(int pedidoId, long lineaId);
    Task ActualizarCantidadAsync(int pedidoId, long lineaId, decimal cantidad);
    Task<List<CarritoItemDto>> ObtenerItemsAsync(int pedidoId);
    Task ActualizarPreciosAsync(int pedidoId);
    Task<int> ContarItemsAsync(int pedidoId);
    Task<decimal> ObtenerTotalAsync(int pedidoId);
    Task VaciarAsync(int pedidoId);

    /// <summary>
    /// Refresca precios de lista y costos desde la BD, y elimina los ítems
    /// cuyo stock actual es cero o negativo.
    /// Con ecommerce/LimitarCantidadPorStock = 1 además reduce al máximo disponible las líneas que lo superan
    /// (y quita las que no alcanzan ni para la cantidad mínima de venta).
    /// Devuelve qué se eliminó y qué se ajustó (listas posiblemente vacías).
    /// </summary>
    Task<SincronizacionCarrito> SincronizarCarritoAsync(int pedidoId);
}
