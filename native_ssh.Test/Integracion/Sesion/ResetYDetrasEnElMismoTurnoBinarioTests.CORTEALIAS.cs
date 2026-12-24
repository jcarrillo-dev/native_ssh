using System.Text.Json.Nodes;
using FluentAssertions;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Sesion
{
    // El corte de ssh_disconnect con dos juegos de claves, por el binario y stdio: un alias de la configuración de ssh de la
    // prueba con su propio IdentityFile (otra sesión) y usuario@servidor:puerto con las claves por defecto de native_ssh.
    // ssh_disconnect(usuario@servidor:puerto) cierra las sesiones de ese destino sean de las claves que sean, así que su corte
    // alcanza también a lo que entró antes por el alias y aún no se había atado. Antes el corte iba por la clave de la sesión
    // (destino y claves): lo del alias no lo veía, se conectaba después del corte, y lo que el modelo lanzaba en el turno
    // siguiente por el alias, ya con la respuesta de ssh_disconnect, corría en esa conexión con lo que había dejado.
    public sealed partial class ResetYDetrasEnElMismoTurnoBinarioTests
    {
        private const string AliasConSuClave = "alias-con-su-clave";

        // El sshd y el binario con las dos identidades: la por defecto (id_ed25519 en el directorio de ssh de native_ssh, sin
        // NATIVE_SSH_IDENTIDADES, que mandaría sobre los IdentityFile del alias) y la del alias, otra clave, las dos
        // autorizadas en el sshd. Nunca el directorio de ssh ni la configuración del usuario.
        private static async Task<Entorno> CrearConDosIdentidadesAsync()
        {
            if (Environment.GetEnvironmentVariable("NATIVE_SSH_IDENTIDADES") is { Length: > 0 })
                throw new InvalidOperationException("NATIVE_SSH_IDENTIDADES está definida en el proceso de pruebas: mandaría sobre el IdentityFile del alias y las dos identidades serían la misma sesión.");

            SshdPropio sshd = new(string.Empty);
            try
            {
                string estado = sshd.Sshd.DirectorioEstado;
                string porDefecto = Path.Combine(estado, "id_ed25519");
                File.Copy(sshd.Sshd.RutaClave, porDefecto);
                File.SetUnixFileMode(porDefecto, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                string claveAlias = Path.Combine(estado, "clave_alias");
                _ = BashLocal.Ejecutar($"ssh-keygen -q -t ed25519 -N '' -C clave-alias -f '{claveAlias}'");
                await File.AppendAllTextAsync(Path.Combine(estado, "authorized_keys"), await File.ReadAllTextAsync(claveAlias + ".pub"));
                string config = Path.Combine(sshd.Directorio, "ssh_config_dos_claves");
                await File.WriteAllTextAsync(config, $"Host {AliasConSuClave}\n  HostName {sshd.Sshd.Host}\n  Port {sshd.Sshd.Puerto}\n  User {sshd.Sshd.Usuario}\n  IdentityFile {claveAlias}\n  IdentitiesOnly yes\n");
                Dictionary<string, string> entorno = new()
                {
                    ["NATIVE_SSH_DIRECTORIO_SSH"] = estado,
                    ["NATIVE_SSH_CONFIG_SSH"] = config
                };
                ClienteMcpBinario cliente = await ClienteMcpBinario.IniciarAsync(entorno);
                return new Entorno(sshd, cliente, AliasConSuClave);
            }
            catch
            {
                sshd.Dispose();
                throw;
            }
        }

        // Precondición de las de abajo: con las dos abiertas, son dos sesiones (una por juego de claves) y
        // ssh_disconnect(usuario@servidor:puerto) cierra las dos.
        [Fact]
        public async Task DosIdentidades_SonDosSesiones_YDisconnectDelServidorCierraLasDos()
        {
            // Arrange
            await using Entorno e = await CrearConDosIdentidadesAsync();
            (bool isErrorAlias, string alias) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Alias, ["comando"] = "echo alias_pid=$$", ["esperarSegundos"] = 30 });
            (bool isErrorServidor, string servidor) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Destino, ["comando"] = "echo servidor_pid=$$", ["esperarSegundos"] = 30 });
            _ = isErrorAlias.Should().BeFalse(alias);
            _ = isErrorServidor.Should().BeFalse(servidor);

            // Act
            (bool isError, string texto) = await e.Cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = e.Destino });

            // Assert
            _ = isError.Should().BeFalse(texto);
            _ = texto.Should().Contain("Se cerraron 2 conexiones", "el alias con su IdentityFile es otra sesión, y ssh_disconnect del servidor las cierra todas");
            _ = e.Sshd.Sshd.ConexionesAceptadas().Should().BeGreaterThanOrEqualTo(2);
        }

        // Sin regresión: ssh_reset_shell justo después de un ssh_disconnect normal (ya respondido), con las dos identidades. Con
        // sinPerfil, por el alias, prepara la sesión sin conectar (no hay ninguna) y el comando siguiente corre en su shell sin
        // perfil; sin sinPerfil, por el servidor, no había sesión. El corte no alcanza a lo que llega después del ssh_disconnect.
        [Fact]
        public async Task ResetJustoDespuesDeUnDisconnect_SigueFuncionando()
        {
            // Arrange
            List<string> desenlaces = [];
            for (int turno = 0; turno < TurnosCorte; turno++)
            {
                await using Entorno e = await CrearConDosIdentidadesAsync();
                foreach (string destino in (string[])[e.Alias, e.Destino])
                {
                    (bool isErrorAbre, string abre) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = destino, ["comando"] = "true", ["esperarSegundos"] = 30 });
                    _ = isErrorAbre.Should().BeFalse(abre);
                }

                (bool isErrorCorte, string corte) = await e.Cliente.LlamarAsync("ssh_disconnect", new JsonObject { ["destino"] = e.Destino });
                _ = isErrorCorte.Should().BeFalse(corte);

                // Act
                (bool isErrorSinPerfil, string sinPerfil) = await e.Cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = e.Alias, ["sinPerfil"] = true });
                (bool isErrorReset, string reset) = await e.Cliente.LlamarAsync("ssh_reset_shell", new JsonObject { ["destino"] = e.Destino });
                (bool isErrorDetras, string detras) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Alias, ["comando"] = "echo detras", ["esperarSegundos"] = 30 });

                // Assert (por turno, al final)
                string desenlace = !isErrorSinPerfil && sinPerfil.Contains("SIN PERFIL", StringComparison.Ordinal) && !sinPerfil.Contains("cortó", StringComparison.Ordinal)
                        && !isErrorReset && reset.Contains("No había sesión", StringComparison.Ordinal)
                        && !isErrorDetras && RegexEstado().Match(detras).Groups["estado"].Value == "Completado" && detras.Contains("detras", StringComparison.Ordinal)
                    ? "funciona" : "otro";
                _salida.WriteLine($"DESENLACE caso=reset_tras_disconnect turno={turno} desenlace={desenlace}");
                desenlaces.Add($"turno {turno}: {desenlace} sinPerfil='{sinPerfil}' reset='{reset}' detras='{detras}'");
            }

            // Assert
            _ = desenlaces.Should().OnlyContain(d => d.Contains(": funciona ", StringComparison.Ordinal), "ssh_reset_shell después de un ssh_disconnect ya respondido no está cortado");
        }

        // [1] ssh_set_cwd por el alias, [2] ssh_disconnect(usuario@servidor:puerto) y [3] ssh_exec por el alias, en una escritura:
        // con otro texto de destino no hay orden entre [2] y lo demás (límite escrito), así que [3] puede fallar sin enviar nada si
        // [1] no se fijó; pero su error no da la razón falsa del «directorio de trabajo anterior» (no lo había), y [3] nunca corre
        // en el directorio que [1] fijara tras el corte.
        [Fact]
        public async Task AliasConSuClave_SetCwdDisconnectYExecEnElMismoTurno_LoDeDetrasNoDaLaRazonFalsa()
        {
            // Arrange
            List<string> desenlaces = [];
            for (int turno = 0; turno < TurnosCorte; turno++)
            {
                await using Entorno e = await CrearConDosIdentidadesAsync();
                const int idDelante = 41100;
                const int idCorte = idDelante + 1;
                const int idDetras = idDelante + 2;
                string directorio = e.Sshd.Directorio;

                // Act
                await e.Cliente.EnviarLineasJuntasAsync(
                    Entorno.Linea(idDelante, "ssh_set_cwd", new JsonObject { ["destino"] = e.Alias, ["ruta"] = directorio }),
                    Entorno.Linea(idCorte, "ssh_disconnect", new JsonObject { ["destino"] = e.Destino }),
                    Entorno.Linea(idDetras, "ssh_exec", new JsonObject { ["destino"] = e.Alias, ["comando"] = "echo detras dir=$PWD home=$HOME", ["esperarSegundos"] = 30 }));
                await e.EsperarRespuestasAsync(idDelante, idCorte, idDetras);

                // Assert (por turno, al final)
                (bool isErrorDelante, string textoDelante) = e.Respuesta(idDelante);
                (bool isErrorDetras, string textoDetras) = e.Respuesta(idDetras);
                string delante = textoDelante.Contains("cortó ese destino antes de que esta llamada se conectara", StringComparison.Ordinal) ? "cortada"
                    : textoDelante.Contains("descartó la sesión de esta llamada", StringComparison.Ordinal) ? "descartada"
                    : !isErrorDelante ? "hecha" : "otro";
                string detras = textoDetras.Contains("directorio de trabajo anterior", StringComparison.Ordinal) ? "razon_falsa"
                    : textoDetras.Contains($"dir={directorio}", StringComparison.Ordinal) ? "en_el_directorio_de_delante"
                    : isErrorDetras && textoDetras.Contains("dejó de ser la del destino", StringComparison.Ordinal) ? "falla_con_la_causa"
                    : !isErrorDetras && RegexDirHome().Match(textoDetras) is { Success: true } dirHome && dirHome.Groups["dir"].Value == dirHome.Groups["home"].Value ? "nueva_en_home"
                    : isErrorDetras ? "falla_otro" : "otro";
                _salida.WriteLine($"DESENLACE caso=setcwd_alias_otro_texto turno={turno} delante={delante} detras={detras}");
                desenlaces.Add($"turno {turno}: {delante} {detras} delante='{textoDelante}' detras='{textoDetras}'");
            }

            // Assert
            _ = desenlaces.Should().NotContain(d => d.Contains(" razon_falsa ", StringComparison.Ordinal) || d.Contains(" en_el_directorio_de_delante ", StringComparison.Ordinal) || d.Contains(" otro ", StringComparison.Ordinal), "lo de detrás no da la razón falsa del directorio anterior ni corre en lo que fijó lo de delante tras el corte");
        }

        // [1] ssh_exec por el alias (con un comando de varios MiB: el SDK enlaza ese argumento en su propia tarea y su herramienta
        // empieza después que la de [2]) y [2] ssh_disconnect(usuario@servidor:puerto), en una escritura y sin sesión; en el turno
        // siguiente, con la respuesta de [2] ya leída, [3] ssh_exec por el alias. [1] llegó antes que el ssh_disconnect y no se
        // había atado: no se conecta ni ejecuta nada después del corte, y [3] va a una conexión nueva, en $HOME.
        [Fact]
        public async Task AliasConSuClave_DisconnectDelServidor_LoDeDelanteNoSeConectaTrasElCorte()
        {
            // Arrange
            List<string> desenlaces = [];
            string relleno = new('#', 4 * 1024 * 1024);
            for (int turno = 0; turno < TurnosCorte; turno++)
            {
                await using Entorno e = await CrearConDosIdentidadesAsync();
                const int idDelante = 41000;
                const int idCorte = idDelante + 1;
                string huella = Path.Combine(e.Sshd.Directorio, $"huella_alias_{turno}");
                JsonObject argumentosDelante = new() { ["destino"] = e.Alias, ["comando"] = $"touch '{huella}'; export NS_DE_DELANTE=turno{turno}; echo delante_pid=$$ {relleno}", ["esperarSegundos"] = 60 };
                int conexionesAntes = e.Sshd.Sshd.ConexionesAceptadas();

                // Act
                await e.Cliente.EnviarLineasJuntasAsync(
                    Entorno.Linea(idDelante, "ssh_exec", argumentosDelante),
                    Entorno.Linea(idCorte, "ssh_disconnect", new JsonObject { ["destino"] = e.Destino }));
                await e.EsperarRespuestasAsync(idDelante, idCorte);
                int conexionesDelTurno = e.Sshd.Sshd.ConexionesAceptadas() - conexionesAntes;
                bool isHuella = File.Exists(huella);
                (bool isErrorDetras, string textoDetras) = await e.Cliente.LlamarAsync("ssh_exec", new JsonObject { ["destino"] = e.Alias, ["comando"] = "echo detras_pid=$$ marca=${NS_DE_DELANTE:-ninguna} dir=$PWD home=$HOME", ["esperarSegundos"] = 30 });

                // Assert (por turno, al final)
                (_, string textoDelante) = e.Respuesta(idDelante);
                string estado = RegexEstado().Match(textoDetras).Groups["estado"].Value;
                string detras = isErrorDetras || estado != "Completado" ? $"detras_{(isErrorDetras ? "error" : estado)}"
                    : textoDetras.Contains($"marca=turno{turno}", StringComparison.Ordinal) ? "contaminada_variable"
                    : textoDetras.Contains("marca=ninguna", StringComparison.Ordinal) && RegexDirHome().Match(textoDetras) is { Success: true } dirHome && dirHome.Groups["dir"].Value == dirHome.Groups["home"].Value ? "nueva"
                    : "otro";
                string delante = textoDelante.Contains("cortó ese destino antes de que esta llamada se conectara", StringComparison.Ordinal)
                    ? isHuella || conexionesDelTurno > 0 ? "cortada_con_envio" : "cortada"
                    : isHuella ? "ejecutada" : "otro";
                _salida.WriteLine($"DESENLACE caso=corte_alias_con_su_clave turno={turno} detras={detras} delante={delante} conexiones={conexionesDelTurno} huella={isHuella}");
                desenlaces.Add($"turno {turno}: {detras} {delante} delante='{(textoDelante.Length > 400 ? textoDelante[..400] : textoDelante)}' corte='{e.Respuesta(idCorte).Texto}' detras='{textoDetras}'");
            }

            // Assert
            _ = desenlaces.Should().OnlyContain(d => d.Contains(": nueva cortada ", StringComparison.Ordinal), "ssh_disconnect(usuario@servidor:puerto) alcanza también lo que entró antes por un alias con su propio IdentityFile: no se conecta ni ejecuta nada después del corte, y lo del turno siguiente va a una conexión nueva");
        }
    }
}
