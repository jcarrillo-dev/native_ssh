using System.Runtime.InteropServices;

namespace NativeSsh.Test.Utilidades
{
    // El sistema para el que se compiló lo que depende del sistema (NativeSshSistema, Directory.Build.props: *.Linux.cs,
    // *.Windows.cs y *.Unix.cs, aquí y en native_ssh) frente al que ejecuta la prueba. Con -p:NativeSshSistema=windows, lo de
    // Windows se compila en Linux y se ejecuta allí: lo que compara algo compilado para un sistema con el runtime de otro (p. ej.
    // el salto de línea) no tiene sentido entonces.
    internal static partial class SistemaCompilado
    {
        // null si el sistema compilado es el que ejecuta; si no, el motivo para saltar lo que los compara.
        internal static string? MotivoSiNoEsElDelRuntime => IsElDelRuntime ? null
            : $"Compilado para {Nombre} (NativeSshSistema) y ejecutado en {RuntimeInformation.OSDescription}: lo compilado para un sistema no se compara con el runtime de otro; esta comprobación corre cuando coinciden.";
    }

    // Solo si el sistema para el que se compiló es el que ejecuta la prueba; si no, se salta con su motivo.
    public sealed class FactMismoSistemaAttribute : FactAttribute
    {
        public override string? Skip
        {
            get => base.Skip ?? SistemaCompilado.MotivoSiNoEsElDelRuntime;
            set => base.Skip = value;
        }
    }
}
