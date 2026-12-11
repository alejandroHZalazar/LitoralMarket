namespace LitoralMarket.Application.Interfaces;

/// <summary>
/// Serializa las operaciones sobre el carrito de un mismo dueño (cliente o invitado), también entre varias instancias de
/// la aplicación. Sin esto, varios "Agregar" simultáneos creaban un pedido borrador cada uno.
/// </summary>
public interface IBloqueoCarrito
{
    /// <summary>Toma el bloqueo del dueño; se libera al descartar el resultado.</summary>
    /// <exception cref="InvalidOperationException">No se pudo tomar dentro del tiempo de espera.</exception>
    Task<IAsyncDisposable> TomarAsync(string dueno);
}
