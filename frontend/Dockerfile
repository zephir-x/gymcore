# Stage 1: Build React/Vite application
FROM node:22-alpine AS build
WORKDIR /app

ARG VITE_API_URL
ENV VITE_API_URL=$VITE_API_URL

COPY package*.json ./
RUN npm install
COPY . .
RUN npm run build

# Stage 2: Serve static bundle via Nginx
FROM nginx:1-alpine
COPY --from=build /app/dist /usr/share/nginx/html
COPY nginx.conf /etc/nginx/conf.d/default.conf

# Strip UTF-8 BOM and Windows CRLF line endings from Nginx config
RUN sed -i '1s/^\xEF\xBB\xBF//' /etc/nginx/conf.d/default.conf && \
    sed -i 's/\r$//' /etc/nginx/conf.d/default.conf

EXPOSE 80
CMD ["nginx", "-g", "daemon off;"]