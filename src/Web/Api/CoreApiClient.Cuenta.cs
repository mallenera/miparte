using MiParte.Contracts;

namespace MiParte.Web.Api;

/// <summary>Cuenta del usuario: vista previa y borrado.</summary>
public sealed partial class CoreApiClient
{
    /// <summary>Qué pasará con cada hogar si el usuario borra su cuenta (<c>GET /api/cuenta</c>). No necesita hogar.</summary>
    /// <param name="ct">Token de cancelación.</param>
    public Task<CuentaResponse> ConsultarBorradoCuentaAsync(CancellationToken ct = default) =>
        _nucleo.ObtenerAsync<CuentaResponse>("api/cuenta", ct);

    /// <summary>Borra la cuenta del usuario sin vuelta atrás (<c>DELETE /api/cuenta?confirmacion=</c>).</summary>
    /// <param name="confirmacion">Texto de confirmación que pide la API.</param>
    /// <param name="ct">Token de cancelación.</param>
    public Task BorrarCuentaAsync(string confirmacion, CancellationToken ct = default) =>
        _nucleo.EnviarSinRespuestaAsync(HttpMethod.Delete, $"api/cuenta?confirmacion={Uri.EscapeDataString(confirmacion)}", ct);
}
