FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src
COPY src/ ./
COPY database/ /database/
WORKDIR /src/PersonalFinance.Api
RUN dotnet restore
RUN dotnet publish -c Release --no-restore \
    -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
ENV ASPNETCORE_ENVIRONMENT=Production
ENV HOME=/home/app
ENV PERSONAL_FINANCE_API_URL=http://0.0.0.0:8080
RUN mkdir -p /home/app/.aspnet/DataProtection-Keys \
    && chown -R app:app /home/app/.aspnet
COPY --from=build /app/publish .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "PersonalFinance.Api.dll"]
