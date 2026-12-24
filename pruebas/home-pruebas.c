// Biblioteca que sshd-local.sh precarga (LD_PRELOAD) en su sshd y en cada sesión: la cuenta de quien pasa las pruebas
// tiene como directorio en passwd el home de prueba de esa instancia, no el suyo. Así sshd pone HOME y el directorio
// inicial en él, '~usuario' y getpwuid lo dan, y lo relativo, '~' y el historial de un 'bash -i' van ahí: ninguna prueba
// puede escribir en el home real del usuario a través del sshd. Solo cambia pw_dir de esa cuenta; el resto de la entrada
// (uid, shell, nombre) y las demás cuentas son las del sistema. Un proceso que vacíe el entorno (env -i) ya no la carga:
// esas pruebas fijan HISTFILE y no escriben en '~'.
// Se compila con -DNS_USUARIO="nombre" -DNS_HOME="/ruta/absoluta".
#define _GNU_SOURCE
#include <dlfcn.h>
#include <pwd.h>
#include <stddef.h>
#include <string.h>
#include <sys/types.h>

static const char usuario[] = NS_USUARIO;
static char home[] = NS_HOME;

static void ajustar(struct passwd *entrada)
{
    if (entrada != NULL && entrada->pw_name != NULL && strcmp(entrada->pw_name, usuario) == 0)
        entrada->pw_dir = home;
}

struct passwd *getpwnam(const char *nombre)
{
    struct passwd *(*real)(const char *) = (struct passwd *(*)(const char *))dlsym(RTLD_NEXT, "getpwnam");
    struct passwd *entrada = real(nombre);
    ajustar(entrada);
    return entrada;
}

struct passwd *getpwuid(uid_t uid)
{
    struct passwd *(*real)(uid_t) = (struct passwd *(*)(uid_t))dlsym(RTLD_NEXT, "getpwuid");
    struct passwd *entrada = real(uid);
    ajustar(entrada);
    return entrada;
}

struct passwd *getpwent(void)
{
    struct passwd *(*real)(void) = (struct passwd *(*)(void))dlsym(RTLD_NEXT, "getpwent");
    struct passwd *entrada = real();
    ajustar(entrada);
    return entrada;
}

int getpwnam_r(const char *nombre, struct passwd *pwd, char *buf, size_t tam, struct passwd **resultado)
{
    int (*real)(const char *, struct passwd *, char *, size_t, struct passwd **) =
        (int (*)(const char *, struct passwd *, char *, size_t, struct passwd **))dlsym(RTLD_NEXT, "getpwnam_r");
    int rc = real(nombre, pwd, buf, tam, resultado);
    if (rc == 0 && resultado != NULL)
        ajustar(*resultado);
    return rc;
}

int getpwuid_r(uid_t uid, struct passwd *pwd, char *buf, size_t tam, struct passwd **resultado)
{
    int (*real)(uid_t, struct passwd *, char *, size_t, struct passwd **) =
        (int (*)(uid_t, struct passwd *, char *, size_t, struct passwd **))dlsym(RTLD_NEXT, "getpwuid_r");
    int rc = real(uid, pwd, buf, tam, resultado);
    if (rc == 0 && resultado != NULL)
        ajustar(*resultado);
    return rc;
}
