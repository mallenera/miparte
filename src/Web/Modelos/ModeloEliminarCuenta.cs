using System.Net;
using MiParte.Contracts;
using MiParte.Web.Api;

namespace MiParte.Web.Modelos;

/// <summary>Situación de la pantalla de borrado de la cuenta.</summary>
public enum EstadoEliminarCuenta
{
    /// <summary>Leyendo qué pasará con cada hogar.</summary>
    Cargando,

    /// <summary>Esperando a que la persona confirme.</summary>
    Listo,

    /// <summary>Petición de borrado en curso.</summary>
    Borrando,

    /// <summary>Cuenta borrada: la página descarta la sesión.</summary>
    Borrada,
}

/// <summary>
/// Estado de «Eliminar mi cuenta»: carga la vista previa (<c>GET /api/cuenta</c>), exige escribir el texto de confirmación y borra.
/// No depende de Blazor; la página solo enlaza, pinta y, al terminar, descarta la sesión.
/// </summary>
/// <param name="api">Cliente de Core.Api.</param>
public sealed class ModeloEliminarCuenta(CoreApiClient api)
{
    /// <summary>Situación actual.</summary>
    public EstadoEliminarCuenta Estado { get; private set; } = EstadoEliminarCuenta.Cargando;

    /// <summary>Hogares del usuario y lo que pasará con cada uno.</summary>
    public IReadOnlyList<HogarAlBorrarCuenta> Hogares { get; private set; } = [];

    /// <summary>Texto que hay que escribir para confirmar (lo dicta la API).</summary>
    public string TextoConfirmacion { get; private set; } = "ELIMINAR";

    /// <summary>Lo que ha escrito la persona en la casilla de confirmación.</summary>
    public string Confirmacion { get; set; } = "";

    /// <summary>Error que mostrar; null si no hay.</summary>
    public string? Error { get; private set; }

    /// <summary>Si algún hogar compartido impide borrar la cuenta hasta que otra persona lo gestione.</summary>
    public bool HayBloqueos => Hogares.Any(h => h.Bloquea);

    /// <summary>Si se puede pulsar «Borrar mi cuenta»: sin bloqueos y con la confirmación escrita tal cual.</summary>
    public bool PuedeBorrar => Estado == EstadoEliminarCuenta.Listo && !HayBloqueos
        && string.Equals(Confirmacion.Trim(), TextoConfirmacion, StringComparison.Ordinal);

    /// <summary>Lee la vista previa; ante un fallo deja el error y sigue en <see cref="EstadoEliminarCuenta.Listo"/> sin hogares.</summary>
    public async Task CargarAsync()
    {
        try
        {
            var r = await api.ConsultarBorradoCuentaAsync();
            Hogares = r.Hogares;
            TextoConfirmacion = r.TextoConfirmacion;
        }
        catch (ApiException e)
        {
            Error = e.Message;
        }
        Estado = EstadoEliminarCuenta.Listo;
    }

    /// <summary>Borra la cuenta si <see cref="PuedeBorrar"/>. Devuelve true si se ha borrado; si no, deja el error.</summary>
    public async Task<bool> BorrarAsync()
    {
        if (!PuedeBorrar) return false;
        Estado = EstadoEliminarCuenta.Borrando;
        Error = null;
        try
        {
            await api.BorrarCuentaAsync(Confirmacion.Trim());
            Estado = EstadoEliminarCuenta.Borrada;
            return true;
        }
        catch (ApiException e)
        {
            Error = e.Codigo == HttpStatusCode.TooManyRequests ? "Has hecho varios intentos seguidos. Espera un rato y vuelve a probar." : e.Message;
            Estado = EstadoEliminarCuenta.Listo;
            // Un 409 suele ser que la situación cambió (p. ej. otra persona dejó de ser admin): se vuelve a leer para enseñarla.
            if (e.Codigo == HttpStatusCode.Conflict)
            {
                var error = Error;
                await CargarAsync();
                Error = error;
            }
            return false;
        }
    }
}
