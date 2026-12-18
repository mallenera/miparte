using System.Net;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using MiParte.Contracts;
using MiParte.Core.Application.Contacto;
using MiParte.Web.Api;
using MiParte.Web.Autenticacion;
using MiParte.Web.Hogares;
using MiParte.Web.Modelos;
using MiParte.Web.Pages;

namespace MiParte.Web.Tests;

/// <summary>Borrado de la propia cuenta (modelo y página) y denuncia de respuestas del asistente.</summary>
public class EliminarCuentaTests : BunitContext
{
    private static readonly DateTimeOffset Ahora = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid Casa = Guid.NewGuid();
    private static readonly Guid Piso = Guid.NewGuid();

    private static CoreApiClient Cliente(ApiFalsa api) => new(new HttpClient(api) { BaseAddress = new Uri("http://localhost:5001/") });

    private static CuentaResponse Previa(bool bloquea = false) => new(
        [new HogarAlBorrarCuenta(Casa, "Casa", true, false), new HogarAlBorrarCuenta(Piso, "Piso", false, bloquea)], "ELIMINAR");

    private (ApiFalsa Api, ServicioSesion Sesion) Registrar(bool conSesion = true)
    {
        var api = new ApiFalsa();
        var reloj = new FakeTimeProvider(Ahora);
        var almacen = new AlmacenMemoria();
        if (conSesion)
            almacen.Datos["miparte.sesion"] = JsonSerializer.Serialize(new SesionSupabase("a", "r", Ahora.AddHours(1), "u1", "ana@ejemplo.es"));
        var auth = new SupabaseAuthClient(
            new HttpClient(ManejadorFalso.Json(HttpStatusCode.OK, "{}")) { BaseAddress = new Uri("https://x.supabase.co/auth/v1/") }, reloj);
        var sesion = new ServicioSesion(auth, almacen, reloj);
        sesion.InicializarAsync().GetAwaiter().GetResult();
        Services.AddSingleton(sesion);
        Services.AddSingleton(Cliente(api));
        Services.AddSingleton(new EstadoHogar(new AlmacenMemoria()));
        var autorizacion = AddAuthorization();
        if (conSesion) autorizacion.SetAuthorized("ana@ejemplo.es");
        return (api, sesion);
    }

    [Fact]
    public async Task Modelo_SoloPermiteBorrarConLaConfirmacionYSinBloqueos()
    {
        var api = new ApiFalsa().Responde("GET /api/cuenta", HttpStatusCode.OK, Previa());
        var m = new ModeloEliminarCuenta(Cliente(api));

        await m.CargarAsync();

        Assert.Equal(2, m.Hogares.Count);
        Assert.False(m.PuedeBorrar);
        m.Confirmacion = "eliminar";
        Assert.False(m.PuedeBorrar);
        m.Confirmacion = " ELIMINAR ";
        Assert.True(m.PuedeBorrar);
    }

    [Fact]
    public async Task Modelo_ConUnHogarQueBloquea_NoDejaBorrar()
    {
        var api = new ApiFalsa().Responde("GET /api/cuenta", HttpStatusCode.OK, Previa(bloquea: true));
        var m = new ModeloEliminarCuenta(Cliente(api)) { Confirmacion = "ELIMINAR" };

        await m.CargarAsync();

        Assert.True(m.HayBloqueos);
        Assert.False(m.PuedeBorrar);
        Assert.False(await m.BorrarAsync());
        Assert.DoesNotContain("DELETE /api/cuenta", api.Recibidas);
    }

    [Fact]
    public async Task Modelo_Borrar_EnviaLaConfirmacion()
    {
        var api = new ApiFalsa()
            .Responde("GET /api/cuenta", HttpStatusCode.OK, Previa())
            .Responde("DELETE /api/cuenta", HttpStatusCode.NoContent);
        var m = new ModeloEliminarCuenta(Cliente(api));
        await m.CargarAsync();
        m.Confirmacion = "ELIMINAR";

        Assert.True(await m.BorrarAsync());

        Assert.Equal(EstadoEliminarCuenta.Borrada, m.Estado);
        Assert.Contains("/api/cuenta?confirmacion=ELIMINAR", api.Consultas);
    }

    [Fact]
    public async Task Modelo_Borrar_ConConflicto_MuestraElMensajeYVuelveALeer()
    {
        var api = new ApiFalsa()
            .Responde("GET /api/cuenta", HttpStatusCode.OK, Previa())
            .Error("DELETE /api/cuenta", HttpStatusCode.Conflict, "En «Piso» eres la única persona que administra el grupo.");
        var m = new ModeloEliminarCuenta(Cliente(api));
        await m.CargarAsync();
        m.Confirmacion = "ELIMINAR";

        Assert.False(await m.BorrarAsync());

        Assert.Contains("«Piso»", m.Error);
        Assert.Equal(EstadoEliminarCuenta.Listo, m.Estado);
        Assert.Equal(2, api.Recibidas.Count(r => r == "GET /api/cuenta"));
    }

    [Fact]
    public void Pagina_SinSesion_ExplicaYLlevaAIniciarSesion_SinLlamarALaApi()
    {
        var (api, _) = Registrar(conSesion: false);

        var cut = Render<EliminarCuenta>();

        Assert.NotNull(cut.Find("a[href=login]"));
        Assert.Contains("privacidad#eliminar-cuenta", cut.Markup);
        Assert.Empty(api.Recibidas);
    }

    [Fact]
    public void Pagina_ConSesion_EnseñaLosHogares_YAlConfirmarBorraYCierraLaSesion()
    {
        var (api, sesion) = Registrar();
        api.Responde("GET /api/cuenta", HttpStatusCode.OK, Previa())
            .Responde("DELETE /api/cuenta", HttpStatusCode.NoContent);

        var cut = Render<EliminarCuenta>();
        cut.WaitForAssertion(() => Assert.Contains("Se elimina con todos sus datos", cut.Markup));
        Assert.Contains("tu miembro queda sin cuenta", cut.Markup);
        Assert.True(cut.Find("button[type=submit]").HasAttribute("disabled"));

        cut.Find("#confirmar-borrar-cuenta").Input("ELIMINAR");
        Assert.False(cut.Find("button[type=submit]").HasAttribute("disabled"));
        cut.Find("form").Submit();

        cut.WaitForAssertion(() => Assert.Contains("Tu cuenta se ha borrado", cut.Find("[role=status]").TextContent));
        Assert.Null(sesion.SesionActual);
    }

    [Fact]
    public async Task Denuncia_EnviaPreguntaYRespuestaAlContactoConSuMotivo()
    {
        var api = new ApiFalsa().Responde("POST /api/contacto", HttpStatusCode.NoContent);
        var m = new ModeloDenunciaRespuesta(Cliente(api), "ana@ejemplo.es");

        await m.DenunciarAsync("¿Cuánto debo?", "Una respuesta ofensiva");

        Assert.Equal(EstadoDenuncia.Enviada, m.Estado);
        using var cuerpo = JsonDocument.Parse(api.Cuerpos["POST /api/contacto"]);
        Assert.Equal(ServicioContacto.MotivoDenunciaIa, cuerpo.RootElement.GetProperty("motivo").GetString());
        Assert.Equal("ana@ejemplo.es", cuerpo.RootElement.GetProperty("email").GetString());
        var mensaje = cuerpo.RootElement.GetProperty("mensaje").GetString()!;
        Assert.Contains("¿Cuánto debo?", mensaje);
        Assert.Contains("Una respuesta ofensiva", mensaje);
    }

    [Fact]
    public async Task Denuncia_SinCorreo_AvisaSinLlamarALaApi()
    {
        var api = new ApiFalsa();
        var m = new ModeloDenunciaRespuesta(Cliente(api), null);

        await m.DenunciarAsync("p", "r");

        Assert.NotNull(m.Error);
        Assert.Empty(api.Recibidas);
    }

    [Fact]
    public void Denuncia_MensajeLargo_CabeEnElLimiteDelContacto()
    {
        var mensaje = ModeloDenunciaRespuesta.Mensaje(new string('p', 5000), new string('r', 5000));

        Assert.True(mensaje.Length <= ServicioContacto.MaxLongitudMensaje, $"Longitud {mensaje.Length}");
        Assert.Contains(new string('r', 2000), mensaje);
    }
}
