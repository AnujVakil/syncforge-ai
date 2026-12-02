#!/bin/sh
set -eu
test -n "$SFTP_PASSWORD"
printf '%s:%s\n' exchange "$SFTP_PASSWORD" | chpasswd
mkdir -p /keys /run/sshd /home/exchange/upload
chown root:root /home/exchange
chmod 755 /home/exchange
chown exchange:exchange /home/exchange/upload
if [ ! -s /keys/ssh_host_ed25519_key ]; then
  ssh-keygen -q -t ed25519 -N '' -f /keys/ssh_host_ed25519_key
fi
if [ -n "${SFTP_AUTHORIZED_KEY:-}" ]; then
  printf '%s\n' "$SFTP_AUTHORIZED_KEY" > /etc/ssh/syncforge_authorized_keys
  chmod 644 /etc/ssh/syncforge_authorized_keys
fi
exec /usr/sbin/sshd -D -e -h /keys/ssh_host_ed25519_key \
  -o "AuthorizedKeysFile=.ssh/authorized_keys /etc/ssh/syncforge_authorized_keys" -o PasswordAuthentication=yes -o PermitRootLogin=no -o AllowUsers=exchange \
  -o ChrootDirectory=/home/exchange -o ForceCommand=internal-sftp -o DisableForwarding=yes
