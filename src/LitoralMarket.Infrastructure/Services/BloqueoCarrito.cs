using System.Security.Cryptography;
using System.Text;
using LitoralMarket.Application.Interfaces;
using LitoralMarket.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace LitoralMarket.Infrastructure.Services;

/// <summary>
/// Bloqueo con GET_LOCK de MySQL: no crea ni modifica nada en la base. El bloqueo pertenece a la conexión, por eso se
/// abre explícitamente la conexión del contexto de la solicitud y se mantiene abierta hasta liberar.
/// </summary>
public class BloqueoCarrito : IBloqueoCarrito
{
    private const int EsperaSegundos = 15;
    private readonly AppDbContext _db;

    public BloqueoCarrito(AppDbContext db) => _db = db;

    public async Task<IAsyncDisposable> TomarAsync(string dueno)
    {
        // Los nombres de GET_LOCK son del SERVIDOR (no de la base) y admiten hasta 64 caracteres: se incluye la base
        // (varias tiendas pueden compartir servidor) y se resume con un hash.
        var nombre = "lm_" + Convert.ToHexString(SHA1.HashData(
            Encoding.UTF8.GetBytes(_db.Database.GetDbConnection().Database + "|" + dueno)));

        await _db.Database.OpenConnectionAsync();
        try
        {
            if (!await AdquirirAsync(nombre, EsperaSegundos))
                throw new InvalidOperationException("El carrito está ocupado. Probá de nuevo en unos segundos.");
        }
        catch
        {
            await _db.Database.CloseConnectionAsync();
            throw;
        }
        return new Liberador(this, nombre);
    }

    // virtual: las pruebas con SQLite no tienen GET_LOCK.
    protected virtual async Task<bool> AdquirirAsync(string nombre, int segundos)
        => await EjecutarAsync("SELECT GET_LOCK(@nombre, @segundos)", nombre, segundos) == 1;

    protected virtual async Task LiberarAsync(string nombre)
        => await EjecutarAsync("SELECT RELEASE_LOCK(@nombre)", nombre, null);

    private async Task<long?> EjecutarAsync(string sql, string nombre, int? segundos)
    {
        await using var cmd = _db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = sql;

        var p = cmd.CreateParameter();
        p.ParameterName = "@nombre";
        p.Value = nombre;
        cmd.Parameters.Add(p);

        if (segundos.HasValue)
        {
            var s = cmd.CreateParameter();
            s.ParameterName = "@segundos";
            s.Value = segundos.Value;
            cmd.Parameters.Add(s);
        }

        var r = await cmd.ExecuteScalarAsync();
        return r is null or DBNull ? null : Convert.ToInt64(r);
    }

    private sealed class Liberador : IAsyncDisposable
    {
        private readonly BloqueoCarrito _bloqueo;
        private readonly string _nombre;

        public Liberador(BloqueoCarrito bloqueo, string nombre)
        {
            _bloqueo = bloqueo;
            _nombre = nombre;
        }

        public async ValueTask DisposeAsync()
        {
            try { await _bloqueo.LiberarAsync(_nombre); }
            catch { /* si la conexión se cortó, MySQL ya liberó el bloqueo */ }
            finally { await _bloqueo._db.Database.CloseConnectionAsync(); }
        }
    }
}
