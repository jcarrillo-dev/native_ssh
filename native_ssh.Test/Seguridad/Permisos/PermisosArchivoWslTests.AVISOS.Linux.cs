using FluentAssertions;
using NativeSsh.Seguridad.Permisos;

namespace NativeSsh.Test.Seguridad.Permisos
{
    // El aviso de ssh_status de una clave o un known_hosts en el disco de Windows («wsl <ruta>») dura lo que dura su causa: si el
    // archivo pasa a un sistema de archivos de Linux (lo que el propio aviso recomienda) o deja de existir, el aviso se quita en
    // la comprobación siguiente. Antes se quedaba para siempre. Y una lectura de la ACL cuyo proceso sale con un código distinto de
    // 0 cuando la llamada que la esperaba ya se canceló sale como cancelación, no como un error de la ACL (que se guardaba un
    // minuto en el known_hosts o descartaba la clave).
    public sealed partial class PermisosArchivoWslTests
    {
        [Fact]
        public void AvisoWsl_ElArchivoPasaALinux_SeQuita()
        {
            // Arrange
            string clave = Archivo(0x180);
            string knownHosts = Archivo(0x180);
            bool isEnWindows = true;
            PermisosArchivo permisos = new()
            {
                IsWsl = true,
                LeerMontaje = _ => isEnWindows ? SinMetadata : null,
                LeerAcl = (_, _) => Acl(),
                Reloj = _reloj
            };
            _ = permisos.DescribirClaveAbierta(clave).Should().BeNull("precondición: la clave se usa");
            permisos.RevisarKnownHosts([knownHosts], null);
            _ = permisos.Avisos.Listar().Should().HaveCount(2, "precondición: los dos avisos del disco de Windows");

            // Act
            isEnWindows = false;
            permisos.Refrescar();
            _ = permisos.DescribirClaveAbierta(clave);
            permisos.RevisarKnownHosts([knownHosts], null);

            // Assert
            _ = (permisos.Avisos.Listar() ?? []).Should().BeEmpty("los dos archivos ya están fuera del disco de Windows");
        }

        [Fact]
        public void AvisoWsl_ElArchivoDejaDeExistir_SeQuita()
        {
            // Arrange
            string clave = Archivo(0x180);
            string knownHosts = Archivo(0x180);
            PermisosArchivo permisos = Permisos(true, SinMetadata, Acl());
            _ = permisos.DescribirClaveAbierta(clave).Should().BeNull("precondición: la clave se usa");
            permisos.RevisarKnownHosts([knownHosts], null);
            _ = permisos.Avisos.Listar().Should().HaveCount(2, "precondición: los dos avisos del disco de Windows");

            // Act
            File.Delete(clave);
            File.Delete(knownHosts);
            _ = permisos.DescribirClaveAbierta(clave);
            permisos.RevisarKnownHosts([knownHosts], null);

            // Assert
            _ = (permisos.Avisos.Listar() ?? []).Should().BeEmpty("los dos archivos ya no existen");
        }

        [Fact]
        public void TryEjecutar_SaleConCodigoDistintoDeCeroYLaLlamadaYaSeCancelo_SaleLaCancelacion()
        {
            // Arrange: 'false' sale con 1; la llamada se cancela en cuanto ha salido, antes de mirar su código.
            using CancellationTokenSource llamada = new();
            string marca = Guid.NewGuid().ToString("N");
            void AlTerminar(string[] argumentos)
            {
                if (argumentos is [var unico] && unico == marca)
                    llamada.Cancel();
            }

            PermisosArchivo.OnProcesoTerminadoPruebaEvent += AlTerminar;
            try
            {
                // Act
                Action ejecutar = () => PermisosArchivo.TryEjecutar("false", [marca], TimeSpan.FromSeconds(30), llamada.Token, out _, out _);

                // Assert
                _ = ejecutar.Should().Throw<OperationCanceledException>("la llamada que esperaba la ACL ya se canceló");
            }
            finally
            {
                PermisosArchivo.OnProcesoTerminadoPruebaEvent -= AlTerminar;
            }
        }

        // El caso complementario: el programa sale con 0 y la llamada se cancela en cuanto ha salido, antes de mirar su código. Lo
        // que leyó ya está completo y vale: se devuelve, no sale la cancelación (solo un error a la vez que la cancelación se toma
        // como la espera cortada).
        [Fact]
        public void TryEjecutar_SaleConCeroYLaLlamadaYaSeCancelo_DevuelveLoLeido()
        {
            // Arrange: 'echo' sale con 0 tras escribir la marca; la llamada se cancela en cuanto ha salido.
            using CancellationTokenSource llamada = new();
            string marca = Guid.NewGuid().ToString("N");
            void AlTerminar(string[] argumentos)
            {
                if (argumentos is [var unico] && unico == marca)
                    llamada.Cancel();
            }

            PermisosArchivo.OnProcesoTerminadoPruebaEvent += AlTerminar;
            try
            {
                // Act
                bool isHecho = PermisosArchivo.TryEjecutar("echo", [marca], TimeSpan.FromSeconds(30), llamada.Token, out string salida, out string? error);

                // Assert
                _ = llamada.IsCancellationRequested.Should().BeTrue("precondición: la llamada se canceló al salir el programa");
                _ = isHecho.Should().BeTrue(error ?? string.Empty);
                _ = salida.Should().Contain(marca);
            }
            finally
            {
                PermisosArchivo.OnProcesoTerminadoPruebaEvent -= AlTerminar;
            }
        }
    }
}
