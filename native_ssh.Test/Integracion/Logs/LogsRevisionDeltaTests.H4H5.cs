using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Logs
{
    // Contra el sshd de la prueba:
    // Con guardarLocal, (A) la vista previa daba «[vacío]» si los últimos 64 KiB del archivo eran una sola línea, y (B) un
    // archivo que termina en una secuencia UTF-8 a medias no se daba por no UTF-8 (el decodificador no se vaciaba al final).
    // Y con docker, si el destino pasa a ser de solo lectura entre la cabecera y el cuerpo, el canal del cuerpo daba el
    // rechazo de una escritura que aconseja usar ssh_logs; ahora se repite como en solo lectura.
    public sealed partial class LogsRevisionDeltaTests
    {
        [Fact]
        public async Task H4_GuardarLocal_UltimaLineaDeMasDe64KiB_LaVistaPreviaNoSaleVacia()
        {
            // Arrange
            string pm2 = Dir("pm2");
            await File.WriteAllTextAsync(Path.Combine(Dir("pm2/logs"), "larga-out.log"), "corta\n" + new string('z', 70_000) + "\n");
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PM2_HOME={pm2}");

            // Act
            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "larga", guardarLocal: true);

            // Assert
            salida.WriteLine(texto[^700..]);
            _ = texto.Should().NotContain("[vacío]").And.Contain("[vista previa: las últimas líneas]\n[…]zzz");
        }

        [Fact]
        public async Task H4_GuardarLocal_Utf8AMediasAlFinal_DiceQueNoEsUtf8()
        {
            // Arrange: «ñ» es C3 B1; el archivo termina en C3.
            string pm2 = Dir("pm2");
            await File.WriteAllBytesAsync(Path.Combine(Dir("pm2/logs"), "corte-out.log"), [.. "linea\nfin "u8, 0xC3]);
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PM2_HOME={pm2}");

            // Act
            string texto = await herramientas.LeerLogsAsync(Destino, "pm2", "corte", guardarLocal: true);

            // Assert
            salida.WriteLine(texto);
            _ = texto.Should().Contain("; no es UTF-8 válido");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task H5_SoloLecturaActivadoEntreCabeceraYCuerpo_NoDaElRechazoDeUnaEscritura(bool isGuardarLocal)
        {
            // Arrange: un docker (script) que se para en 'container inspect' (la cabecera) hasta que la prueba lo suelta.
            string bin = Dir("bin");
            string marca = Path.Combine(_directorio, "inspect_esperando");
            string senal = Path.Combine(_directorio, "inspect_sigue");
            Ejecutable(Path.Combine(bin, "docker"), $"#!/bin/sh\ncase \"$1\" in\n  container) : > '{marca}'; timeout 60 sh -c 'until [ -e \"$1\" ]; do sleep 0.1; done' sh '{senal}'; echo 'running|0|2026-11-05T00:00:00Z' ;;\n  logs) echo 'linea del contenedor' ;;\nesac\n");
            using SocketsUnixCortos socket = SocketDocker(out string rutaSocket);
            HerramientasSsh herramientas = CrearSinSoloLectura($"SetEnv PATH={bin}:/usr/bin:/bin DOCKER_HOST=unix://{rutaSocket}");

            // Act
            Task<string> logs = Intento(() => herramientas.LeerLogsAsync(Destino, "docker", "web", guardarLocal: isGuardarLocal));
            using (CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30)))
                while (!File.Exists(marca))
                    await Task.Delay(50, plazo.Token);
            _ = await herramientas.ActivarSoloLectura("127.0.0.1");
            File.WriteAllText(senal, string.Empty);
            string texto = await logs;

            // Assert: el docker de la prueba es un script sin la marca del cliente, así que en solo lectura se rechaza sin
            // ejecutarlo; lo que no puede salir es el rechazo de una escritura que manda usar ssh_logs.
            salida.WriteLine(texto);
            _ = texto.Should().NotContain("la escritura de ssh_logs").And.Contain("solo lectura");
        }
    }
}
