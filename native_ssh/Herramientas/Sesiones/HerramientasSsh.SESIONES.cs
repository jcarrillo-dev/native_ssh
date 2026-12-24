using System.Text;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        // «usuario@servidor:puerto (claves)» o solo las claves de cada una, separadas por '; '.
        private static string DescribirCerradas(ReadOnlySpan<DestinoSsh> destinos, bool isConDestino)
        {
            StringBuilder texto = new();
            foreach (DestinoSsh destino in destinos)
            {
                if (texto.Length > 0)
                    _ = texto.Append("; ");
                if (isConDestino)
                    _ = texto.Append(destino.Clave).Append(" (");
                _ = destino.Identidades is null ? texto.Append("las claves de native_ssh") : texto.Append("IdentityFile ").AppendJoin(", ", destino.Identidades);
                if (isConDestino)
                    _ = texto.Append(')');
            }

            return texto.ToString();
        }

        // Con un alias, ssh_disconnect y ssh_status dicen qué otras sesiones suyas siguen abiertas (null si ninguna): las de
        // otro usuario o puerto y las que llegaron al tope de alias sin guardar este. Para cada grupo, el destino que las
        // cierra solas si lo hay; si no, lo que cerraría además cada destino posible (GestorSesiones.BuscarPistasAlias lo
        // calcula con el criterio de ssh_disconnect), o que ninguno las cierra y por qué. Nunca sugiere un destino que se rechazaría.
        private static string? TextoPistas(DestinoSsh resuelto, ReadOnlySpan<PistaAlias> pistas, GestorSesiones gestor)
        {
            if (resuelto.Alias is not { } alias || pistas.Length == 0)
                return null;

            StringBuilder texto = new();
            bool isPrimeraOtros = true;
            foreach (PistaAlias pista in pistas)
            {
                if (pista.IsEnElTope)
                    continue;

                _ = isPrimeraOtros
                    ? texto.Append($"Siguen abiertas sesiones de '{alias}' para otro usuario o puerto (su User o Port cambió con la sesión viva, o se abrieron con otro usuario o puerto): ")
                    : texto.Append("; ");
                isPrimeraOtros = false;
                AnadirPista(texto, pista, gestor, $"ssh_disconnect con '{alias}' la cierra cuando su configuración vuelva a ese usuario y puerto");
            }

            if (!isPrimeraOtros)
                _ = texto.Append(" (ssh_status sin destino las muestra todas).");

            bool isPrimeraTope = true;
            foreach (PistaAlias pista in pistas)
            {
                if (!pista.IsEnElTope)
                    continue;

                _ = isPrimeraTope
                    ? texto.Append(isPrimeraOtros ? "" : " ").Append($"Sesiones que ya recuerdan {GestorSesiones.MaxAliasPorSesion} alias y no guardaron '{alias}' (si buscas una abierta con este alias antes de cambiar su configuración, puede ser una de ellas): ")
                    : texto.Append("; ");
                isPrimeraTope = false;
                AnadirPista(texto, pista, gestor, null);
            }

            if (!isPrimeraTope)
                _ = texto.Append(" (ssh_status sin destino las muestra todas).");
            return texto.ToString();
        }

        // «viejas, que se cierra con X» si un candidato las cierra solas; si no, qué más cerraría cada uno que las alcanza, o
        // que ninguno las cierra (con el motivo y, si se da, cuándo las cierra el alias).
        private static void AnadirPista(StringBuilder texto, PistaAlias pista, GestorSesiones gestor, string? cierreConElAlias)
        {
            DescribirViejas(texto, pista.Viejas);
            if (pista.Exacto is { } exacto)
            {
                _ = texto.Append(", que se cierra con ").Append(exacto.Texto);
                return;
            }

            bool hasAlcanzan = false;
            foreach (CandidatoCierre candidato in pista.Candidatos)
                hasAlcanzan |= candidato.IsAlcanzaTodas;

            if (!hasAlcanzan)
            {
                // Solo de los candidatos se sabe: «no hay destino» sería falso si otro alias que la sesión recuerda la alcanza.
                _ = texto.Append(": no se cierra con ");
                for (int i = 0; i < pista.Candidatos.Length; i++)
                    _ = texto.Append(i == 0 ? "" : " ni con ").Append(pista.Candidatos[i].Texto);
                _ = texto.Append(" (");
                for (int i = 0; i < pista.Candidatos.Length; i++)
                {
                    CandidatoCierre candidato = pista.Candidatos[i];
                    _ = texto.Append(i == 0 ? "" : "; ").Append(candidato.Texto).Append(candidato.Error is { } error ? $" se rechaza: {error.TrimEnd('.')}" : " no la alcanza");
                }

                _ = texto.Append(')');
                if (cierreConElAlias is not null)
                    _ = texto.Append("; ").Append(cierreConElAlias);
                return;
            }

            bool isUnCandidato = pista.Candidatos.Length == 1;
            if (isUnCandidato)
                _ = texto.Append(": ").Append(pista.Candidatos[0].Texto).Append(" no la cierra sola: ");
            else
            {
                _ = texto.Append(": ni ");
                for (int i = 0; i < pista.Candidatos.Length; i++)
                    _ = texto.Append(i == 0 ? "" : " ni ").Append(pista.Candidatos[i].Texto);
                _ = texto.Append(" la cierran sola: ");
            }

            // Los dos cierran lo mismo (p. ej. el IdentityFile del alias pasó a ser el de otra sesión del mismo destino): una vez.
            if (!isUnCandidato && IsMismoCierre(pista.Candidatos))
            {
                DescribirAdemas(texto.Append("los dos cerrarían también "), pista.Candidatos[0], gestor);
                return;
            }

            for (int c = 0; c < pista.Candidatos.Length; c++)
            {
                CandidatoCierre candidato = pista.Candidatos[c];
                _ = texto.Append(c == 0 ? "" : "; ");
                if (!isUnCandidato)
                    _ = texto.Append(candidato.Texto).Append(' ');
                if (candidato.Error is { } error)
                    _ = texto.Append("se rechaza: ").Append(error.TrimEnd('.'));
                else if (!candidato.IsAlcanzaTodas)
                    _ = texto.Append("no la alcanza");
                else
                    DescribirAdemas(texto.Append("cerraría también "), candidato, gestor);
            }
        }

        private static bool IsMismoCierre(ReadOnlySpan<CandidatoCierre> candidatos)
        {
            SesionShell[] primero = candidatos[0].Ademas;
            foreach (CandidatoCierre candidato in candidatos)
            {
                if (!candidato.IsAlcanzaTodas || candidato.Ademas.Length != primero.Length)
                    return false;

                foreach (SesionShell sesion in candidato.Ademas)
                    if (!IsIncluida(primero, sesion))
                        return false;
            }

            return true;
        }

        private static bool IsIncluida(ReadOnlySpan<SesionShell> sesiones, SesionShell sesion)
        {
            foreach (SesionShell otra in sesiones)
                if (ReferenceEquals(otra, sesion))
                    return true;

            return false;
        }

        private static void DescribirAdemas(StringBuilder texto, CandidatoCierre candidato, GestorSesiones gestor)
        {
            for (int i = 0; i < candidato.Ademas.Length; i++)
                DescribirSesion(texto.Append(i == 0 ? "" : ", "), candidato.Ademas[i], gestor);
        }

        // Los usuario@servidor:puerto de las sesiones viejas, cada uno una vez, con sus comandos en curso.
        private static void DescribirViejas(StringBuilder texto, ReadOnlySpan<SesionShell> viejas)
        {
            using PooledListRef<string> claves = new();
            foreach (SesionShell sesion in viejas)
                if (claves.IndexOf(sesion.Destino.Clave) < 0)
                    claves.Add(sesion.Destino.Clave);

            for (int i = 0; i < claves.Tamaño; i++)
            {
                _ = texto.Append(i == 0 ? "" : ", ").Append(claves[i]);
                StringBuilder enCurso = new();
                foreach (SesionShell sesion in viejas)
                    if (string.Equals(sesion.Destino.Clave, claves[i], StringComparison.Ordinal))
                        DescribirEnCurso(enCurso, sesion);
                if (enCurso.Length > 0)
                    _ = texto.Append(" (").Append(enCurso).Append(')');
            }
        }

        // «usuario@servidor:puerto (claves; alias a, b; comando en curso id «comando»; N en cola)».
        private static void DescribirSesion(StringBuilder texto, SesionShell sesion, GestorSesiones gestor)
        {
            DestinoSsh destino = sesion.Destino;
            _ = texto.Append(destino.Clave).Append(" (");
            _ = destino.Identidades is null ? texto.Append("las claves de native_ssh") : texto.Append("IdentityFile ").AppendJoin(", ", destino.Identidades);
            string[] alias = gestor.AliasDe(sesion);
            if (alias.Length > 0)
                _ = texto.Append("; alias ").AppendJoin(", ", alias);
            StringBuilder enCurso = new();
            DescribirEnCurso(enCurso, sesion);
            _ = enCurso.Length > 0 ? texto.Append("; ").Append(enCurso).Append(')') : texto.Append(')');
        }

        private static void DescribirEnCurso(StringBuilder texto, SesionShell sesion)
        {
            // La sesión del comando en curso se anota antes de leerlo (OtrasSesionesDelDestino no anota las otras sesiones):
            // su cierre espera a esta llamada, o la respuesta falla cerrada.
            if (sesion.PeticionActual is { } actual)
            {
                ContextoTapado.Anotar(actual.SecretosSesion);
                _ = texto.Append(texto.Length > 0 ? "; " : "").Append($"comando en curso {actual.IdTexto} «{RecortarDescripcion(actual)}»");
            }

            int enCola = sesion.ComandosEnCola;
            if (enCola > 0)
                _ = texto.Append(texto.Length > 0 ? "; " : "").Append($"{enCola} en cola");
            int lecturas = sesion.CanalesExecActivos;
            if (lecturas > 0)
                _ = texto.Append(texto.Length > 0 ? "; " : "").Append($"{lecturas} canal(es) aparte en curso (lecturas, transferencias o tareas de native_ssh)");
        }
    }
}
