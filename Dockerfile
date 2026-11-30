FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY CRM/CRM.csproj CRM/
RUN dotnet restore CRM/CRM.csproj

COPY CRM/ CRM/
RUN dotnet publish CRM/CRM.csproj --configuration Release --no-restore \
    --output /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# Render terminates HTTPS at its edge and forwards HTTP to the container.
# Enable this cloud-proxy setting only behind that controlled ingress.
ENV ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_ENVIRONMENT=Production \
    ASPNETCORE_FORWARDEDHEADERS_ENABLED=true \
    DefaultCommissionRate=0.03 \
    LOCALAPPDATA=/var/data

# ASP.NET uses LOCALAPPDATA/ASP.NET/DataProtection-Keys for its key ring.
# Mount the Render persistent disk here to retain uploads and cookie keys.
# DocumentStorage__RootPath is configured in Render after attaching the disk.
RUN mkdir -p /var/data

COPY --from=build /out/ ./
EXPOSE 10000

# The shell expands Render's PORT; exec preserves graceful shutdown signals.
CMD ["sh", "-c", "exec dotnet CRM.dll --urls \"http://0.0.0.0:${PORT:-10000}\""]
