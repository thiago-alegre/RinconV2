# Backups y recuperación de RinconV2

## Alcance

Cada juego de backup contiene tres archivos con la misma marca temporal:

- `rinconv2_YYYYMMDD_HHMMSS.dump`: PostgreSQL en formato personalizado.
- `rinconv2_uploads_YYYYMMDD_HHMMSS.tar.gz`: fotos persistentes.
- `rinconv2_YYYYMMDD_HHMMSS.manifest`: nombres, tamaños y hashes SHA-256.

La publicación, las claves y las credenciales no se incluyen. Las claves de Data Protection se administran aparte en `/var/lib/rinconv2/keys`.

## Seguridad

- Las credenciales viven únicamente en `/etc/rinconv2/backup.env`, con modo `600`.
- `rclone.conf` permanece fuera del repositorio.
- El servicio permite escritura únicamente en el directorio de configuración de rclone para que OAuth pueda persistir la renovación del token.
- Los archivos se crean con modo `600` y los directorios con modo `700`.
- `flock` evita dos ejecuciones simultáneas.
- No se utiliza `rclone sync`.
- La retención está desactivada por defecto.
- Un fallo remoto conserva el juego local completo y devuelve un código distinto de cero.

## Instalación o actualización

No ejecutar estos pasos sin un backup manual validado de la versión anterior.

1. Copiar los scripts:

   ```bash
   install -o root -g root -m 0700 scripts/backup-postgres.sh /usr/local/sbin/rinconv2-backup
   install -o root -g root -m 0700 scripts/backup-alert.sh /usr/local/sbin/rinconv2-backup-alert
   install -o root -g root -m 0700 scripts/restore-rinconv2.sh /usr/local/sbin/rinconv2-restore-test
   ```

2. Comparar `deploy/config/rinconv2-backup.env.example` con `/etc/rinconv2/backup.env`. No reemplazar la contraseña ni el archivo rclone por archivos del repositorio.

3. Instalar las unidades:

   ```bash
   install -o root -g root -m 0644 deploy/systemd/rinconv2-backup.service /etc/systemd/system/
   install -o root -g root -m 0644 deploy/systemd/rinconv2-backup.timer /etc/systemd/system/
   install -o root -g root -m 0644 deploy/systemd/rinconv2-backup-alert@.service /etc/systemd/system/
   systemctl daemon-reload
   systemctl enable rinconv2-backup.timer
   ```

4. Mantener inicialmente:

   ```text
   RETENTION_ENABLED=false
   ```

5. Validar configuración sin mostrar secretos:

   ```bash
   systemd-analyze verify /etc/systemd/system/rinconv2-backup.service \
     /etc/systemd/system/rinconv2-backup.timer \
     /etc/systemd/system/rinconv2-backup-alert@.service
   systemctl cat rinconv2-backup.service
   systemctl list-timers rinconv2-backup.timer --all --no-pager
   ```

## Primera ejecución controlada

```bash
systemctl start rinconv2-backup.service
systemctl status rinconv2-backup.service --no-pager -l
journalctl -u rinconv2-backup.service -n 100 --no-pager -l
cat /var/lib/rinconv2/backup/status.env
```

El estado esperado es `BACKUP_SUCCESS`. Validar el juego local:

```bash
latest_dump="$(ls -1t /var/backups/rinconv2/rinconv2_*.dump | head -n 1)"
latest_uploads="$(ls -1t /var/backups/rinconv2/rinconv2_uploads_*.tar.gz | head -n 1)"
pg_restore --list "$latest_dump" >/dev/null && echo "Base válida"
tar -tzf "$latest_uploads" >/dev/null && echo "Fotos válidas"
rclone lsl "rincon-drive:Backups RinconV2"
```

## Estados

- `BACKUP_SUCCESS`: juego local y remoto verificados.
- `BACKUP_LOCAL_SUCCESS_REMOTE_FAILED`: los archivos locales son válidos, pero Drive falló.
- `BACKUP_DATABASE_FAILED`: PostgreSQL no respondió o `pg_dump` falló.
- `BACKUP_UPLOADS_FAILED`: la ruta o compresión de fotos falló.
- `BACKUP_VALIDATION_FAILED`: validación, espacio o configuración inválidos.
- `BACKUP_RETENTION_FAILED`: el backup existe, pero la etapa de retención falló.
- `BACKUP_CONCURRENT_EXECUTION`: ya había otra ejecución.
- `BACKUP_INTERNAL_FAILED`: error inesperado.

## Retención

Con `RETENTION_ENABLED=false`, el script enumera candidatos locales y ejecuta la limpieza remota con `--dry-run`. Revisar varios días de logs antes de habilitarla.

Para activarla, confirmar primero que el último juego exista localmente y en Drive, y cambiar solamente:

```text
RETENTION_ENABLED=true
```

La limpieza está limitada a nombres de RinconV2 dentro de sus directorios dedicados.

## Restauración aislada periódica

Nunca utilizar la base productiva como destino de una prueba.

```bash
export BACKUP_FILE=/var/backups/rinconv2/rinconv2_FECHA.dump
export UPLOADS_FILE=/var/backups/rinconv2/rinconv2_uploads_FECHA.tar.gz
export RESTORE_DB_NAME=rinconv2_restore_test
export RESTORE_UPLOADS_DIR=/var/tmp/rinconv2-uploads-restore-test
export DB_ADMIN_USER=postgres
export RESTORE_CONFIRM=isolated
sudo -E -u postgres /usr/local/sbin/rinconv2-restore-test
```

Verificar tablas y cantidades en la base aislada, comparar fotos y luego eliminar manualmente los destinos de prueba. El script se niega a sobrescribir una base o directorio existente.

## Recuperación de PostgreSQL

En un incidente real, detener RinconV2, crear una base vacía con el propietario correcto y restaurar:

```bash
systemctl stop rinconv2
sudo -u postgres createdb --owner=rinconv2_app rinconv2
sudo -u postgres pg_restore --dbname=rinconv2 --no-owner --no-privileges /ruta/rinconv2_FECHA.dump
```

No ejecutar `createdb` sobre una base existente. La eliminación o reemplazo de la base dañada requiere una decisión y un respaldo previo.

## Recuperación de fotos

Restaurar primero en un directorio temporal, revisar el contenido y después copiarlo conservando propiedad y permisos:

```bash
install -d -m 0700 /var/tmp/rinconv2-uploads-recovery
tar -C /var/tmp/rinconv2-uploads-recovery -xzf /ruta/rinconv2_uploads_FECHA.tar.gz
```

El destino productivo es `/var/lib/rinconv2/uploads/products`, propiedad de `rinconv2:rinconv2`.

## Pérdida completa del VPS

1. Instalar Ubuntu, .NET 8, PostgreSQL, Nginx y rclone.
2. Crear el usuario, directorios y base de RinconV2.
3. Publicar una versión compatible de la aplicación.
4. Recuperar el dump y las fotos desde Drive.
5. Restaurar PostgreSQL y los archivos persistentes.
6. Configurar variables, Data Protection, systemd, Nginx y TLS.
7. Verificar `/health/ready`, login, productos, cuentas, ventas, pagos y fotos.
8. Reinstalar y probar el backup antes de cerrar el incidente.

## Alertas

Si `ALERT_EMAIL` está configurado y `/usr/sbin/sendmail` funciona, `OnFailure` envía el estado y los últimos registros. La entrega debe probarse expresamente; la presencia de Postfix no garantiza recepción externa.
