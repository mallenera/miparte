using System.Net;
using System.Net.Http.Json;
using Npgsql;
using MiParte.Contracts;
using static MiParte.Core.Tests.ApiPostgresTests;

namespace MiParte.Core.Tests;

/// <summary>
/// Borrado de la propia cuenta (GET y DELETE /api/cuenta) contra PostgreSQL real: la función borrar_cuenta_usuario, sus cascadas y
/// que la API la puede ejecutar con el rol miparte_api. Se saltan sin MIPARTE_TEST_DB.
/// </summary>
public class CuentaPostgresTests
{
    private const string Confirmar = "/api/cuenta?confirmacion=ELIMINAR";

    private static async Task<long> ContarAsync(string sql, Guid id)
    {
        await using var conn = new NpgsqlConnection(Cadena);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", id);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    /// <summary>Crea un hogar de Ana y une a Beto con una invitación; devuelve el hogar.</summary>
    private static async Task<HogarResumen> HogarCompartidoAsync(Entorno e, Guid ana, Guid beto)
    {
        var hogar = await CrearHogar(e.Cliente(ana), "Casa compartida", "Ana");
        var inv = await Leer<InvitacionCreada>(
            await e.Cliente(ana, hogar.Id).PostAsJsonAsync("/api/invitaciones", new CrearInvitacionRequest(null)), HttpStatusCode.Created);
        await Leer<HogarResumen>(await e.Cliente(beto).PostAsJsonAsync("/api/invitaciones/aceptar", new AceptarInvitacionRequest(inv.Token, "Beto")));
        return hogar;
    }

    [SkippableFact]
    public async Task Borrar_SinNadieMas_EliminaElHogarYElUsuario()
    {
        Skip.If(string.IsNullOrEmpty(Cadena), "MIPARTE_TEST_DB no definida");
        await using var e = new Entorno();
        var ana = await e.CrearUsuarioAsync();
        var hogar = await CrearHogar(e.Cliente(ana), "Casa sola", "Ana");

        var previa = await Leer<CuentaResponse>(await e.Cliente(ana).GetAsync("/api/cuenta"));
        var h = Assert.Single(previa.Hogares);
        Assert.True(h.SeElimina);
        Assert.False(h.Bloquea);

        Assert.Equal(HttpStatusCode.NoContent, (await e.Cliente(ana).DeleteAsync(Confirmar)).StatusCode);
        Assert.Equal(0, await ContarAsync("select count(*) from public.hogar where id = @id", hogar.Id));
        Assert.Equal(0, await ContarAsync("select count(*) from auth.users where id = @id", ana));
    }

    [SkippableFact]
    public async Task Borrar_SinConfirmacion_Responde400_YNoBorraNada()
    {
        Skip.If(string.IsNullOrEmpty(Cadena), "MIPARTE_TEST_DB no definida");
        await using var e = new Entorno();
        var ana = await e.CrearUsuarioAsync();
        await CrearHogar(e.Cliente(ana), "Casa", "Ana");

        Assert.Equal(HttpStatusCode.BadRequest, (await e.Cliente(ana).DeleteAsync("/api/cuenta?confirmacion=eliminar")).StatusCode);
        Assert.Equal(1, await ContarAsync("select count(*) from auth.users where id = @id", ana));
    }

    [SkippableFact]
    public async Task Borrar_EnHogarCompartido_DesvinculaElMiembro_BorraSusPersonales_YConservaLoComun()
    {
        Skip.If(string.IsNullOrEmpty(Cadena), "MIPARTE_TEST_DB no definida");
        await using var e = new Entorno();
        var ana = await e.CrearUsuarioAsync();
        var beto = await e.CrearUsuarioAsync();
        var hogar = await HogarCompartidoAsync(e, ana, beto);
        var cb = e.Cliente(beto, hogar.Id);
        var yo = (await Leer<List<MiembroDto>>(await cb.GetAsync("/api/miembros"))).Single(m => m.Nombre == "Beto");
        var categoria = (await Leer<List<CategoriaDto>>(await cb.GetAsync("/api/categorias"))).First();
        var perfil = (await Leer<List<PerfilRepartoDto>>(await cb.GetAsync("/api/perfiles"))).Single(p => p.Modo == "partes");
        var hoy = new DateOnly(2027, 3, 15); // mes abierto
        var personal = await Leer<GastoResponse>(await cb.PostAsJsonAsync("/api/gastos",
            new GastoRequest(hoy, 12m, categoria.Id, yo.Id, perfil.Id, "Mío", Personal: true)), HttpStatusCode.Created);
        var comun = await Leer<GastoResponse>(await cb.PostAsJsonAsync("/api/gastos",
            new GastoRequest(hoy, 40m, categoria.Id, yo.Id, perfil.Id, "Compra")), HttpStatusCode.Created);

        var previa = await Leer<CuentaResponse>(await e.Cliente(beto).GetAsync("/api/cuenta"));
        Assert.False(Assert.Single(previa.Hogares).SeElimina);

        Assert.Equal(HttpStatusCode.NoContent, (await e.Cliente(beto).DeleteAsync(Confirmar)).StatusCode);

        Assert.Equal(0, await ContarAsync("select count(*) from auth.users where id = @id", beto));
        Assert.Equal(0, await ContarAsync("select count(*) from public.gasto where id = @id", personal.Id));
        Assert.Equal(1, await ContarAsync("select count(*) from public.gasto where id = @id", comun.Id));
        var miembros = await Leer<List<MiembroDto>>(await e.Cliente(ana, hogar.Id).GetAsync("/api/miembros"));
        var exBeto = miembros.Single(m => m.Id == yo.Id);
        Assert.False(exBeto.Vinculado);
        Assert.True(exBeto.Activo);
        Assert.Equal("miembro", exBeto.Rol);
    }

    [SkippableFact]
    public async Task Borrar_UnicoAdminDeHogarCompartido_Responde409_YNoBorraNada()
    {
        Skip.If(string.IsNullOrEmpty(Cadena), "MIPARTE_TEST_DB no definida");
        await using var e = new Entorno();
        var ana = await e.CrearUsuarioAsync();
        var beto = await e.CrearUsuarioAsync();
        var hogar = await HogarCompartidoAsync(e, ana, beto);

        var previa = await Leer<CuentaResponse>(await e.Cliente(ana).GetAsync("/api/cuenta"));
        Assert.True(Assert.Single(previa.Hogares).Bloquea);

        var r = await e.Cliente(ana).DeleteAsync(Confirmar);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Contains("Casa compartida", await r.Content.ReadAsStringAsync());
        Assert.Equal(1, await ContarAsync("select count(*) from auth.users where id = @id", ana));
        Assert.Equal(1, await ContarAsync("select count(*) from public.hogar where id = @id", hogar.Id));
    }
}
