FROM node:22-alpine AS build
WORKDIR /web
COPY src/SyncForge.Web/package*.json ./
RUN npm ci
COPY src/SyncForge.Web/ ./
COPY samples/ /samples/
RUN npm run build

FROM nginx:alpine
RUN apk upgrade --no-cache
COPY infrastructure/docker/nginx.conf /etc/nginx/conf.d/default.conf
COPY --from=build /web/dist /usr/share/nginx/html
