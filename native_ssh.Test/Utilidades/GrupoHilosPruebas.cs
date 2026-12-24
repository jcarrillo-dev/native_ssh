using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace NativeSsh.Test.Utilidades
{
    // El grupo de hilos del proceso de pruebas empieza con hilos para lo que bloquea al arrancar la suite: cada SshdPropio y
    // cada SshdLocal bloquean el hilo que los crea mientras corre sshd-local.sh, y xUnit crea las clases de prueba casi siempre
    // en hilos del grupo. Al arrancar la suite se juntan cientos de arranques; el grupo añade hilos poco a poco y, mientras,
    // el trabajo encolado tarda en empezar. Con este mínimo crea los hilos en cuanto hacen falta. Medido con MuestreoPool en
    // una pasada entera con él y otra sin él (16 CPU): en el primer minuto, los trabajos que tardaron más de 100 ms en empezar
    // bajaron del 22 % al 2 % y el p99 de su espera, de 552 a 94 ms. No se ha medido que quite rojas. Límite: no quita la carga
    // de CPU de esos arranques ni el bloqueo de cada uno.
    internal static class GrupoHilosPruebas
    {
        [ModuleInitializer]
        [SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "El mínimo tiene que valer desde el arranque de la suite, antes de la primera prueba.")]
        internal static void Ajustar()
        {
            ThreadPool.GetMinThreads(out int trabajadores, out int entradaSalida);
            _ = ThreadPool.SetMinThreads(Math.Max(trabajadores, 4 * Environment.ProcessorCount), entradaSalida);
        }
    }
}
