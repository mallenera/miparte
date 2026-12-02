--
-- Name: borrar_cuenta_usuario(uuid); Type: FUNCTION; Schema: public; Owner: -
--

-- Borra la cuenta de un usuario (DELETE /api/cuenta, que exige Google Play): miparte_api no tiene acceso al esquema auth, así que
-- lo hace esta función con los privilegios de su dueño y solo la puede ejecutar miparte_api. Las reglas que pueden impedirlo
-- (único admin o único que gestiona permisos de un hogar compartido) las comprueba antes ServicioCuenta; aquí solo se ejecuta.
-- Por cada hogar del usuario:
--  - si no queda nadie más con cuenta activo, el hogar se elimina entero (nadie más podría entrar a verlo);
--  - si queda alguien, su miembro pasa a «sin cuenta» (sin rol de admin ni permisos propios) para que los gastos compartidos y la
--    liquidación sigan cuadrando, y se borran sus avisos push, sus gastos personales de los meses abiertos (los de meses cerrados
--    los protege gasto_mes_abierto; nadie más puede verlos y se van con el hogar) y sus recurrentes personales.
-- Al final se borra el usuario de auth.users: sus invitaciones creadas se van en cascada y las usadas quedan sin usuario.
CREATE FUNCTION public.borrar_cuenta_usuario(p_user_id uuid) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER
    SET search_path TO ''
    AS $$
declare
    r record;
begin
    if p_user_id is null then
        raise exception 'Falta el usuario';
    end if;

    for r in select m.id, m.hogar_id from public.miembro m where m.user_id = p_user_id order by m.hogar_id loop
        -- Mismo bloqueo que las altas y bajas de miembros (RepositorioMiembros), para no cruzarse con otra persona que se va a la vez.
        perform pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtext(r.hogar_id::text));

        if exists (select 1 from public.miembro o
                    where o.hogar_id = r.hogar_id and o.id <> r.id and o.user_id is not null and o.activo) then
            delete from public.suscripcion_push where miembro_id = r.id;
            delete from public.gasto g
             where g.hogar_id = r.hogar_id and g.es_personal and g.pagado_por = r.id
               and not exists (select 1 from public.mes_cerrado c
                                where c.hogar_id = g.hogar_id and c.mes = pg_catalog.date_trunc('month', g.fecha)::date);
            -- gasto.gasto_recurrente_id no borra en cascada: el recurrente al que aún apunta un gasto de un mes cerrado se desactiva.
            delete from public.gasto_recurrente gr
             where gr.hogar_id = r.hogar_id and gr.es_personal and gr.pagado_por = r.id
               and not exists (select 1 from public.gasto g where g.hogar_id = gr.hogar_id and g.gasto_recurrente_id = gr.id);
            update public.gasto_recurrente set activo = false
             where hogar_id = r.hogar_id and es_personal and pagado_por = r.id;
            update public.miembro set user_id = null, rol = 'miembro', permisos = null where id = r.id;
        else
            delete from public.hogar where id = r.hogar_id;
        end if;
    end loop;

    delete from auth.users where id = p_user_id;
end
$$;


--
-- Name: FUNCTION borrar_cuenta_usuario(p_user_id uuid); Type: ACL; Schema: public; Owner: -
--

REVOKE ALL ON FUNCTION public.borrar_cuenta_usuario(p_user_id uuid) FROM PUBLIC;
REVOKE ALL ON FUNCTION public.borrar_cuenta_usuario(p_user_id uuid) FROM anon, authenticated;
GRANT ALL ON FUNCTION public.borrar_cuenta_usuario(p_user_id uuid) TO miparte_api;
