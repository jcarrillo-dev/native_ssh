using FluentAssertions;
using NativeSsh.Protocolo.Respuestas;

namespace NativeSsh.Test.Protocolo.Respuestas
{
    public class RespuestaSinBashTests
    {
        [Theory]
        [InlineData("exec bash --noediting --norc --noprofile\r\n-ash: exec: line 1: bash: not found\r\n", "-ash: exec: line 1: bash: not found")]
        [InlineData("ash: bash: not found\n", "ash: bash: not found")]
        [InlineData("sh: 1: exec: bash: not found\n", "sh: 1: exec: bash: not found")]
        [InlineData("zsh: command not found: bash\n", "zsh: command not found: bash")]
        [InlineData("-sh: bash: command not found\n", "-sh: bash: command not found")]
        [InlineData("timeout: failed to run command ‘bash’: No such file or directory\n", "timeout: failed to run command ‘bash’: No such file or directory")]
        [InlineData("timeout: failed to run command 'bash': No such file or directory\n", "timeout: failed to run command 'bash': No such file or directory")]
        [InlineData("-ash: exec: line 1: bash: not found\u001b[0m\r", "-ash: exec: line 1: bash: not found")]
        [InlineData(" exec env -u ENV bash --noediting --norc --noprofile\r\nenv: ‘bash’: No such file or directory\r\n", "env: ‘bash’: No such file or directory")]
        [InlineData("env: can't execute 'bash': No such file or directory\n", "env: can't execute 'bash': No such file or directory")]
        public void BuscarLinea_ConLaRespuestaDeUnShellSinBash_DevuelveEsaLineaLimpia(string texto, string linea)
        {
            // Act
            string? encontrada = RespuestaSinBash.BuscarLinea(texto);

            // Assert
            _ = encontrada.Should().Be(linea);
        }


        // Lo que escriben env y timeout cuando no encuentran bash, traducido: el de GNU coreutils traduce el mensaje y las
        // comillas según el idioma de la sesión (medido con coreutils 9.12, LANGUAGE=<idioma>: «» en es y ru, « » con espacios
        // duros en fr, „“ en de, „” en pl, "" en it y zh_CN, “” en pt_BR, `' en ja), y el texto que va entre el nombre del
        // programa y bash cambia (o va detrás, en de y ja). El de busybox no traduce y usa la misma forma en env y timeout; el
        // env de BSD y los de POSIX no ponen comillas. Se reconocen por la forma, no por el texto.
        [Theory]
        [InlineData("env: «bash»: No existe el fichero o el directorio")]
        [InlineData("$ $ $ env: «bash»: No existe el fichero o el directorio")]
        [InlineData("env: «\u00a0bash\u00a0»: Aucun fichier ou dossier de ce nom")]
        [InlineData("env: „bash“: Datei oder Verzeichnis nicht gefunden")]
        [InlineData("env: \"bash\": File o directory non esistente")]
        [InlineData("env: “bash”: Arquivo ou diretório inexistente")]
        [InlineData("env: „bash”: Nie ma takiego pliku ani katalogu")]
        [InlineData("env: «bash»: Нет такого файла или каталога")]
        [InlineData("env: `bash': そのようなファイルやディレクトリはありません")]
        [InlineData("env: \"bash\": 没有那个文件或目录")]
        [InlineData("env: bash: No such file or directory")]
        [InlineData("timeout: fallo al ejecutar la orden «bash»: No existe el fichero o el directorio")]
        [InlineData("timeout: impossible d'exécuter la commande «\u00a0bash\u00a0»: Aucun fichier ou dossier de ce nom")]
        [InlineData("timeout: der Befehl „bash“ konnte nicht ausgeführt werden: Datei oder Verzeichnis nicht gefunden")]
        [InlineData("timeout: impossibile eseguire il comando \"bash\": File o directory non esistente")]
        [InlineData("timeout: falha ao executar o comando “bash”: Arquivo ou diretório inexistente")]
        [InlineData("timeout: nie udało się uruchomić polecenia „bash”: Nie ma takiego pliku ani katalogu")]
        [InlineData("timeout: не удалось выполнить команду «bash»: Нет такого файла или каталога")]
        [InlineData("timeout: コマンド `bash' の実行に失敗しました: そのようなファイルやディレクトリはありません")]
        [InlineData("timeout: 无法运行命令 \"bash\": 没有那个文件或目录")]
        [InlineData("timeout: can't execute 'bash': No such file or directory")]
        [InlineData("timeout: bash: No such file or directory")]
        public void BuscarLinea_ConLaRespuestaDeEnvOTimeoutEnCualquierIdioma_DevuelveEsaLinea(string linea)
        {
            // Act
            string? encontrada = RespuestaSinBash.BuscarLinea($"exec env -u ENV bash --noediting --norc --noprofile\r\n{linea}\r\n");

            // Assert
            _ = encontrada.Should().Be(linea);
        }

        // Un servidor con bash cuyo perfil (o el propio env) escribe otra cosa: una línea que solo menciona bash, el error de
        // env o de timeout con otro programa, o con un nombre que contiene bash, no es la de un servidor sin bash.
        [Theory]
        [InlineData("bash: warning: setlocale: LC_ALL: cannot change locale (es_ES.UTF-8)\n")]
        [InlineData("env: «python»: No existe el fichero o el directorio\n")]
        [InlineData("env: ‘python’: No such file or directory\n")]
        [InlineData("timeout: fallo al ejecutar la orden «rg»: No existe el fichero o el directorio\n")]
        [InlineData("env: «bashx»: No existe el fichero o el directorio\n")]
        [InlineData("env: «mibash»: No existe el fichero o el directorio\n")]
        [InlineData("env: «/opt/bash/bin/python»: No existe el fichero o el directorio\n")]
        [InlineData("env: «python»: No existe el fichero o el directorio; bash: hola\n")]
        [InlineData("miprograma-env: «bash»: hola\n")]
        [InlineData("echo env: usa bash para todo\n")]
        public void BuscarLinea_ConOtroProgramaOUnaLineaQueSoloNombraBash_DevuelveNull(string texto)
        {
            // Act
            string? encontrada = RespuestaSinBash.BuscarLinea(texto);

            // Assert
            _ = encontrada.Should().BeNull();
        }

        [Theory]
        [InlineData("")]
        [InlineData("ash: rg: not found\n")]
        [InlineData("bash: foo: command not found\n")]
        [InlineData("bash: /x: No such file or directory\n")]
        [InlineData("bashrc: not found\n")]
        [InlineData("mibash: not found\n")]
        public void BuscarLinea_SinQueFalteBash_DevuelveNull(string texto)
        {
            // Act
            string? encontrada = RespuestaSinBash.BuscarLinea(texto);

            // Assert
            _ = encontrada.Should().BeNull();
        }

        [Fact]
        public void Limpiar_AcotaLaLineaYQuitaLosCaracteresDeControl()
        {
            // Act
            string limpia = RespuestaSinBash.Limpiar($"\u0007{new string('x', 1000)}\r");

            // Assert
            _ = limpia.Should().Be(new string('x', 300));
        }

        [Fact]
        public void Describir_NombraBashYQueNativeSshLoNecesita()
        {
            // Act
            string mensaje = RespuestaSinBash.Describir("u@h:22", "ash: bash: not found", isLogin: false);
            string login = RespuestaSinBash.Describir("u@h:22", "-ash: exec: line 1: bash: not found", isLogin: true);

            // Assert
            _ = mensaje.Should().Contain("no tiene bash").And.Contain("«ash: bash: not found»").And.Contain("native_ssh lo necesita").And.Contain("No se ejecutó nada")
                .And.NotContain("ssh_stat").And.NotContain("ssh_read_file");
            _ = mensaje.Should().Contain("el shell del usuario, con -c y sin login, respondió").And.NotContain("shell de login");
            _ = login.Should().Contain("el shell de login respondió");
            _ = (RespuestaSinBash.IsMensajeSinBash(mensaje), RespuestaSinBash.IsMensajeSinBash(login)).Should().Be((true, true));
            _ = RespuestaSinBash.IsMensajeSinBash("ash: bash: not found").Should().BeFalse();
            _ = RespuestaSinBash.IsMensajeSinBash(null).Should().BeFalse();
        }

        // Quien responde que falta bash no siempre es el shell: la apertura lanza bash con 'exec env -u ENV bash …' (con login
        // y sin perfil), así que sin bash responde env; y dentro de un canal exec puede responder el timeout de coreutils. El
        // mensaje nombra al que respondió y desde qué shell se lanzó.
        [Theory]
        [InlineData("env: ‘bash’: No such file or directory", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «env: ‘bash’: No such file or directory»")]
        [InlineData("env: can't execute 'bash': No such file or directory", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «env: can't execute 'bash': No such file or directory»")]
        [InlineData("env: can't execute 'bash': No such file or directory", false, "el env con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «")]
        [InlineData("timeout: failed to run command ‘bash’: No such file or directory", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «")]
        [InlineData("-ash: exec: line 1: bash: not found", true, "(el shell de login respondió: «-ash: exec: line 1: bash: not found»)")]
        [InlineData("ash: bash: not found", false, "(el shell del usuario, con -c y sin login, respondió: «ash: bash: not found»)")]
        [InlineData("-ash: env: not found; bash: not found", true, "(el shell de login respondió: «")]
        [InlineData("ns-sinbash:~$ ns-sinbash:~$ env: can't execute 'bash': No such file or directory", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «ns-sinbash:~$ ns-sinbash:~$ env: ")]
        [InlineData("$ $ $ env: «bash»: No existe el fichero o el directorio", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «$ $ $ env: «bash»: No existe el fichero o el directorio»")]
        [InlineData("env: «bash»: No existe el fichero o el directorio", false, "el env con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «")]
        [InlineData("env: „bash“: Datei oder Verzeichnis nicht gefunden", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «")]
        [InlineData("env: `bash': そのようなファイルやディレクトリはありません", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «")]
        [InlineData("env: bash: No such file or directory", true, "el env con que native_ssh lanza bash desde el shell de login respondió: «")]
        [InlineData("timeout: fallo al ejecutar la orden «bash»: No existe el fichero o el directorio", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «")]
        [InlineData("timeout: der Befehl „bash“ konnte nicht ausgeführt werden: Datei oder Verzeichnis nicht gefunden", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «")]
        [InlineData("timeout: impossible d'exécuter la commande «\u00a0bash\u00a0»: Aucun fichier ou dossier de ce nom", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «")]
        [InlineData("timeout: can't execute 'bash': No such file or directory", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «")]
        [InlineData("timeout: bash: No such file or directory", false, "el timeout con que native_ssh lanza bash desde el shell del usuario, con -c y sin login, respondió: «")]
        public void Describir_DiceQuienRespondio(string linea, bool isLogin, string esperado)
        {
            // Act
            string mensaje = RespuestaSinBash.Describir("u@h:22", linea, isLogin);

            // Assert
            _ = mensaje.Should().StartWith("El servidor u@h:22 no tiene bash (").And.Contain(esperado).And.Contain("native_ssh lo necesita");
            _ = RespuestaSinBash.IsMensajeSinBash(mensaje).Should().BeTrue();
        }
    }
}
