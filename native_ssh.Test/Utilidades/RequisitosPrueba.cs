using System.Globalization;
using System.Linq;
using System.Reflection;
using Xunit.Sdk;

namespace NativeSsh.Test.Utilidades
{
    // Lo que una prueba necesita de esta máquina para tener algo que comprobar (un programa, systemd, un grupo, una medida
    // pedida): sin ello, la prueba o la fila se omite con su motivo, en lugar de salir como correcta sin comprobar nada (antes,
    // un 'if (…) return;' al principio). Se decide al descubrir las pruebas, con comprobaciones baratas que no lanzan ningún
    // proceso (nada de lo que pide la categoría Integracion: ni sshd ni unshare). Lo que solo se sabe en ejecución (el sudo
    // simulado con otros usuarios, un programa de un contenedor) no se omite: la prueba falla y nombra el requisito.
    // NATIVE_SSH_PRUEBAS_SIN_REQUISITO=<nombre>[,<nombre>…] da por ausentes esos requisitos aunque estén (para ver las omisiones).
    public enum RequisitoEnum
    {
        Rg,
        GrepAvisaDeBarras,
        Journalctl,
        JournalRemoto,
        SystemdEnLaMaquina,
        Setfacl,
        OtroGrupo,
        Medida,
        MedidaTransferencia
    }

    public static class RequisitosPrueba
    {
        public const string VariableSinRequisito = "NATIVE_SSH_PRUEBAS_SIN_REQUISITO";

        // La especificación de la medición de las transferencias (TransferenciaMedicionTests).
        public const string TransferenciaMedicion = "NATIVE_SSH_MEDIR_TRANSFERENCIA";

        public const string JournalRemotoRuta = "/usr/lib/systemd/systemd-journal-remote";

        // Donde se busca un programa del sistema (los shells de las filas de InlineDataPrograma).
        public static readonly string[] DirectoriosProgramas = ["/usr/bin", "/bin"];

        private static readonly Lazy<string?> GrupoAjeno = new(CalcularOtroGrupo);

        // El aviso de una '\\' que sobra («stray \\ before d») es del grep de GNU desde la 3.8: se busca su texto en el programa, sin lanzarlo. El
        // primero del PATH, que es el que usan las pruebas de los motores.
        private static readonly Lazy<bool> HasGrepElAvisoDeBarras = new(() =>
            (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Select(d => Path.Combine(d, "grep")).FirstOrDefault(File.Exists) is { } grep
            && File.ReadAllBytes(grep).AsSpan().IndexOf("stray \\ before"u8) >= 0);

        // Lo que falta para 'requisito' (el motivo de la omisión), o null si está.
        public static string? Falta(RequisitoEnum requisito) =>
            IsForzado(requisito.ToString()) ? $"Requisito {requisito} dado por ausente con {VariableSinRequisito}."
            : requisito switch
            {
                RequisitoEnum.Rg => File.Exists("/usr/bin/rg") || File.Exists("/usr/local/bin/rg") ? null : "Sin rg en esta máquina (/usr/bin/rg ni /usr/local/bin/rg): el camino de rg no se puede comprobar.",
                RequisitoEnum.GrepAvisaDeBarras => HasGrepElAvisoDeBarras.Value ? null : "El grep de esta máquina no avisa de una '\\' que sobra: lo hace el de GNU desde la 3.8.",
                RequisitoEnum.Journalctl => File.Exists("/usr/bin/journalctl") ? null : "Sin /usr/bin/journalctl en esta máquina.",
                RequisitoEnum.JournalRemoto => File.Exists(JournalRemotoRuta) ? null : $"Sin {JournalRemotoRuta} (systemd-journal-remote): no se puede crear el journal propio de la prueba.",
                RequisitoEnum.SystemdEnLaMaquina => Directory.Exists("/run/systemd/system") ? null : "Esta máquina no arrancó con systemd (no existe /run/systemd/system).",
                RequisitoEnum.Setfacl => Programa("setfacl") is null ? "Sin setfacl en esta máquina (/usr/bin ni /bin; paquete acl)." : null,
                RequisitoEnum.OtroGrupo => GrupoAjeno.Value is null ? "El usuario que pasa las pruebas no tiene ningún grupo aparte del suyo: no hay otro grupo al que dar el fichero." : null,
                RequisitoEnum.Medida => Environment.GetEnvironmentVariable("NATIVE_SSH_MEDIR") is { Length: > 0 } ? null : "Medida a mano: solo con NATIVE_SSH_MEDIR.",
                // La de las transferencias lleva su especificación en su propia variable: con NATIVE_SSH_MEDIR=1 (la de las medidas
                // de memoria) corría y fallaba al leerla.
                RequisitoEnum.MedidaTransferencia => Environment.GetEnvironmentVariable(TransferenciaMedicion) is { Length: > 0 } ? null : $"Medida a mano: solo con {TransferenciaMedicion}.",
                _ => throw new ArgumentOutOfRangeException(nameof(requisito), requisito, "Requisito sin comprobación.")
            };

        // El primero que falte, o null si están todos.
        public static string? Falta(IEnumerable<RequisitoEnum> requisitos) => requisitos.Select(Falta).FirstOrDefault(f => f is not null);

        // Sin el programa 'nombre' en /usr/bin ni /bin, el motivo; null si está.
        public static string? FaltaPrograma(string nombre) =>
            IsForzado(nombre) ? $"Programa {nombre} dado por ausente con {VariableSinRequisito}."
            : Programa(nombre) is null ? $"Sin {nombre} en esta máquina ({string.Join(" ni ", DirectoriosProgramas)})." : null;

        // La ruta de 'nombre' en /usr/bin o /bin, o null.
        public static string? Programa(string nombre) => DirectoriosProgramas.Select(d => Path.Combine(d, nombre)).FirstOrDefault(File.Exists);

        // Un grupo del usuario distinto de su uid al que se le puede dar un fichero, o null (de /proc/self/status y
        // /proc/self/gid_map, sin lanzar nada).
        public static string? OtroGrupo => GrupoAjeno.Value;

        private static bool IsForzado(string nombre) =>
            Environment.GetEnvironmentVariable(VariableSinRequisito) is { Length: > 0 } forzados && forzados.Split(',').Any(f => f.Trim() == nombre);

        private static string? CalcularOtroGrupo() =>
            OperatingSystem.IsLinux() ? ElegirOtroGrupo(File.ReadAllLines("/proc/self/status"), File.ReadAllLines("/proc/self/gid_map")) : null;

        // De las líneas de /proc/self/status, el primer grupo del usuario (el gid real de 'Gid:' y los de 'Groups:') que no es su
        // uid real y que está mapeado en su espacio de nombres de usuario (un tramo de gid_map: «dentro fuera longitud»). En un
        // espacio de nombres sin los grupos del anfitrión, 'Groups:' los da como el gid de desbordamiento (65534), que no está
        // mapeado: chgrp a él falla (EINVAL), y antes la prueba no se omitía y fallaba. Tampoco miraba el gid real: una cuenta
        // cuyo grupo primario no es su uid y sin otros grupos se omitía en falso.
        internal static string? ElegirOtroGrupo(string[] status, string[] gidMap)
        {
            string uid = Campos(status, "Uid:")[0];
            (ulong Dentro, ulong Longitud)[] tramos = [.. gidMap.Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length > 0)
                .Select(p => p.Length == 3 ? (ulong.Parse(p[0], CultureInfo.InvariantCulture), ulong.Parse(p[2], CultureInfo.InvariantCulture)) : throw new InvalidOperationException($"/proc/self/gid_map trae una línea que no es «dentro fuera longitud»: {string.Join(' ', p)}"))];
            bool IsMapeado(string grupo)
            {
                ulong gid = ulong.Parse(grupo, CultureInfo.InvariantCulture);
                return tramos.Any(t => gid >= t.Dentro && gid - t.Dentro < t.Longitud);
            }

            return Campos(status, "Gid:").Take(1).Concat(Campos(status, "Groups:")).FirstOrDefault(g => g != uid && IsMapeado(g));
        }

        private static string[] Campos(string[] lineas, string clave)
        {
            string linea = lineas.FirstOrDefault(l => l.StartsWith(clave, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"/proc/self/status no trae la línea {clave}");
            return linea[clave.Length..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        }
    }

    // Un [Fact] que se omite con su motivo si falta alguno de 'requisitos'.
    public sealed class FactRequisitoAttribute(params RequisitoEnum[] requisitos) : FactAttribute
    {
        public override string? Skip
        {
            get => base.Skip ?? RequisitosPrueba.Falta(requisitos);
            set => base.Skip = value;
        }
    }

    // Una [Theory] entera que se omite con su motivo si falta alguno de 'requisitos'.
    public sealed class TheoryRequisitoAttribute(params RequisitoEnum[] requisitos) : TheoryAttribute
    {
        public override string? Skip
        {
            get => base.Skip ?? RequisitosPrueba.Falta(requisitos);
            set => base.Skip = value;
        }
    }

    // Una fila de [Theory] como InlineData, que se omite con su motivo si falta 'requisito'.
    [DataDiscoverer("Xunit.Sdk.DataDiscoverer", "xunit.core")]
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class InlineDataRequisitoAttribute(RequisitoEnum requisito, params object?[] datos) : DataAttribute
    {
        public override string? Skip
        {
            get => base.Skip ?? RequisitosPrueba.Falta(requisito);
            set => base.Skip = value;
        }

        public override IEnumerable<object?[]> GetData(MethodInfo testMethod) => [datos];
    }

    // Una fila de [Theory] cuyo primer dato es un programa: se omite con su motivo si ese programa no está en esta máquina.
    [DataDiscoverer("Xunit.Sdk.DataDiscoverer", "xunit.core")]
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class InlineDataProgramaAttribute(string programa, params object?[] resto) : DataAttribute
    {
        public override string? Skip
        {
            get => base.Skip ?? RequisitosPrueba.FaltaPrograma(programa);
            set => base.Skip = value;
        }

        public override IEnumerable<object?[]> GetData(MethodInfo testMethod) => [[programa, .. resto]];
    }

    // Las filas de un miembro (como MemberData) partidas por su primer dato, el motor de búsqueda: con isRg, solo las de
    // «rg», que se omiten sin rg en la máquina; sin isRg, las demás, que corren siempre.
    [DataDiscoverer("Xunit.Sdk.MemberDataDiscoverer", "xunit.core")]
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed class FilasMotorAttribute(string miembro, bool isRg) : MemberDataAttributeBase(miembro, [])
    {
        public override string? Skip
        {
            get => base.Skip ?? (isRg ? RequisitosPrueba.Falta(RequisitoEnum.Rg) : null);
            set => base.Skip = value;
        }

        public override IEnumerable<object?[]> GetData(MethodInfo testMethod) =>
            base.GetData(testMethod).Where(fila => (fila.Length > 0 && fila[0] is "rg") == isRg);

        protected override object?[] ConvertDataItem(MethodInfo testMethod, object? item) =>
            item as object?[] ?? throw new ArgumentException($"{MemberName}: cada fila tiene que ser un object[] (es {item?.GetType().Name ?? "null"}).", nameof(item));
    }
}
