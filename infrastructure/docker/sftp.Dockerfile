FROM alpine:3.24
RUN apk upgrade --no-cache && apk add --no-cache openssh-server && adduser -D exchange
COPY infrastructure/docker/sftp-entrypoint.sh /usr/local/bin/start-sftp
EXPOSE 22
ENTRYPOINT ["/bin/sh", "/usr/local/bin/start-sftp"]
