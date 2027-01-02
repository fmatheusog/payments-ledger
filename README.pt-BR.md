# Payments Ledger

[English](README.md) | **Português**

Uma carteira digital construída sobre um ledger de partidas dobradas, com foco em consistência, idempotência e auditoria.

[Explore a demo gravada](https://fmatheusog.github.io/payments-ledger/) · Rode a carteira com `docker compose up --build --wait`.

> **Status:** a carteira local permite sessões fictícias, consulta de saldo, extrato e transferências com repetição segura. A demo pública permite explorar a execução concorrente. A conciliação está planejada.

## Explore a execução concorrente

A demo é somente leitura e usa contas fictícias. Em uma execução controlada da API e do PostgreSQL reais, 200 requisições aguardaram simultaneamente entre dez contas. A gravação contém 160 postagens, 10 replays, 10 conflitos de chave e 20 recusas por saldo insuficiente. Os 320 lançamentos somam zero. Abra as respostas reais, filtre por conta ou resultado e avance pelos lançamentos na ordem do ledger.

A página oferece links para o commit da captura e os testes de verificação. O CI valida o arquivo versionado e captura uma nova execução para conferir as mesmas invariantes. Na carteira local, abra a mesma tela em **Explore the recorded run**. O formato e a ordem estão descritos na [ADR da gravação](docs/adr/0011-recorded-tour.md).

## Rodar a carteira localmente

Em um clone limpo com Docker e os plugins Compose e Buildx:

```sh
docker compose up --build --wait
```

Abra [a carteira](http://127.0.0.1:4231), escolha um cliente fictício e transfira dinheiro para outro cliente. O Compose inicia o PostgreSQL, executa as migrações e os depósitos iniciais e aguarda a API ler o cadastro de clientes. `docker compose down` para os serviços e preserva o volume do banco. Entre novamente depois que a API reiniciar.

A carteira e o banco escutam apenas em loopback. Defina `LEDGER_APP_PORT` e `LEDGER_DB_PORT` para escolher outras portas no host. A aplicação roda com um usuário sem privilégios, usa um sistema de arquivos somente leitura e recebe apenas a senha da role de aplicação do banco.

### Ler o extrato

Cada linha mostra a data, a outra parte, a descrição, o valor e o saldo depois dele. **Show older entries** lê as próximas 20 com um cursor, então uma transferência que chegue nesse meio-tempo não repete nem esconde uma linha. Abrir uma linha mostra o seu próprio lançamento, nunca o saldo da outra parte. Veja a [decisão de ordenação](docs/adr/0014-wallet-statement-order.md).

### Recuperar uma transferência

Uma queda de conexão pode ocultar uma transferência já lançada. A carteira guarda o pedido revisado e sua chave na aba atual. Se o mesmo cliente recarregar a página com uma transferência salva, a carteira pode usar a chave original para recuperar o recibo. Se o resultado continuar incerto, **Retry transfer** reaproveita o mesmo pedido. Ao recuperar o recibo original, a carteira consulta o saldo atual separadamente. Fechar a aba pode descartar o pedido guardado. Veja a [decisão de idempotência](docs/adr/0007-idempotency-keys.md).

## Desenvolver localmente

Instale o SDK do .NET 11, Node 26 e pnpm. Inicie a API com `dotnet run --project src/Api`.
Em outro terminal, rode `pnpm --dir web install --frozen-lockfile` e `pnpm --dir web dev`.
Abra [a aplicação web de desenvolvimento](http://127.0.0.1:4230). O servidor de desenvolvimento usa a API na porta 4231. Para testar transferências nesse modo, inicie o banco, aplique as migrações e rode o seed conforme os passos abaixo.

Na raiz do repositório, rode `node tests/wallet-browser.mjs` para executar os testes da carteira no Chromium. Instale antes as dependências web e o Chromium com `pnpm --dir web exec playwright install chromium`. O teste cria e remove seu próprio projeto Compose.

### Banco local

Rode `docker compose up db --wait` para iniciar o PostgreSQL na porta local 4232. Defina as senhas de desenvolvimento no terminal sem exibi-las. No Bash:

```sh
LEDGER_ADMIN_PASSWORD="$(docker compose exec -T db printenv POSTGRES_PASSWORD)"
LEDGER_OWNER_PASSWORD="$(docker compose exec -T db printenv LEDGER_OWNER_PASSWORD)"
LEDGER_APP_PASSWORD="$(docker compose exec -T db printenv LEDGER_APP_PASSWORD)"
export LEDGER_ADMIN_PASSWORD LEDGER_OWNER_PASSWORD LEDGER_APP_PASSWORD
```

No PowerShell:

```powershell
$env:LEDGER_ADMIN_PASSWORD = docker compose exec -T db printenv POSTGRES_PASSWORD
$env:LEDGER_OWNER_PASSWORD = docker compose exec -T db printenv LEDGER_OWNER_PASSWORD
$env:LEDGER_APP_PASSWORD = docker compose exec -T db printenv LEDGER_APP_PASSWORD
```

Rode `dotnet run --project src/Database -- migrate` para aplicar os arquivos SQL e `dotnet test --project tests/Integration` para testar as roles reais em uma cópia isolada do banco. Apenas os testes usam a senha de administrador para criar e remover seus bancos.

Rode `dotnet run --project src/Database -- seed` para criar oito clientes fictícios e lançar seus depósitos iniciais. Repetir o comando preserva os saldos e o histórico de transações.

Rode `dotnet run --project src/Database -- verify` para recalcular os saldos e conferir o ledger em um snapshot somente leitura. A verificação usa apenas a senha da aplicação e retorna o código de saída 1 quando encontra um problema.

## Problema

O dinheiro precisa circular entre contas sem que um centavo seja perdido, duplicado ou fique sem explicação, mesmo quando requisições são repetidas, chegam ao mesmo tempo ou falham no meio do caminho.

## Princípios

1. **O banco de dados recusa dinheiro errado.** Toda transação soma zero, e o histórico não pode ser editado. Triggers, constraints e permissões garantem isso, não só o código ([como](docs/adr/0006-database-guarantees.md)).
2. **Transferências simultâneas nunca deixam uma conta negativa.** As contas são bloqueadas antes da leitura do saldo, sempre na mesma ordem, e por isso também não há deadlocks ([como](docs/adr/0005-balance-and-locking.md)).
3. **Repetir uma requisição nunca movimenta o dinheiro duas vezes.** A chave da requisição e o dinheiro são gravados juntos, ou nada é gravado ([como](docs/adr/0007-idempotency-keys.md)).
4. **Toda diferença é explicada.** O ledger é comparado com o extrato de um provedor fictício, e as correções são novas transações ([como](docs/adr/0009-reconciliation.md)).
5. **Uma garantia precisa de prova.** Testes roteirizados removem os bloqueios e precisam falhar com um erro conhecido, como um deadlock ([como](docs/architecture.md#testing-strategy)).
6. **Custo zero como premissa.** O GitHub Pages serve a gravação de uma execução real. A carteira roda localmente com um comando.

## Documentação

Os documentos técnicos estão em inglês.

- [Requisitos](docs/requirements.md)
- [Arquitetura](docs/architecture.md)
- [Registros de decisão](docs/adr/README.md)

## Arquitetura planejada

```mermaid
flowchart LR
    U[Cliente ou operador] --> W[Aplicação web]
    W --> A[API]
    A --> WA[Carteira]
    A --> R[Conciliação]
    WA --> L[Ledger]
    R --> L
    L --> D[(PostgreSQL)]
    D -->|eventos| N[Notificações]
```

Um processo, um banco de dados e módulos separados pelo compilador ([por quê](docs/adr/0002-dotnet-modular-monolith.md)).

## Escopo planejado

- **Front-end:** saldo, extrato, transferências, tela de conciliação e uma execução gravada de transferências simultâneas para explorar
- **Back-end:** ledger de partidas dobradas, API idempotente, controle de concorrência, eventos confiáveis, conciliação
- **Infraestrutura:** contêineres, CI com um PostgreSQL real, playbook Ansible e simulação de restauração testados no CI

**Fora do escopo:** dinheiro real, provedores de pagamento reais e conformidade regulatória. Todos os dados serão fictícios.

**Limites conhecidos:** não há senha, então qualquer pessoa pode entrar como qualquer cliente fictício. Um backup diário pode perder até um dia, o que não seria aceitável com dinheiro real.

## Stack

| Área | Escolha |
|---|---|
| Front-end | React, TypeScript, Tailwind CSS |
| Back-end | C#, .NET 11, ASP.NET Core, Dapper |
| Banco de dados | PostgreSQL 18 |
| Testes | xUnit, Vitest, Playwright |
| Infraestrutura | Docker Compose, GitHub Actions, GitHub Pages para a demo, playbook Ansible testado no CI contra um contêiner (não há servidor no ar) |

## Roadmap

- [x] **Planejamento:** requisitos, arquitetura e primeiros registros de decisão
- [x] **Fundação:** estrutura do repositório, CI, banco de dados e as garantias do ledger
- [x] **Primeira transferência:** da tela até o banco de dados, iniciada com um comando
- [x] **Concorrência e idempotência:** requisições repetidas, transferências simultâneas e falhas no meio do caminho
- [x] **Demo pública:** uma execução gravada de transferências simultâneas, para explorar no GitHub Pages
- [ ] **Carteira:** extrato (pronto), depósitos, saques e notificações
- [ ] **Conciliação:** importação do extrato, diferenças e sua resolução
- [ ] **Robustez:** desempenho, segurança e acessibilidade
- [ ] **Entrega:** simulação de restauração, playbook Ansible testado no CI, tour gravado na demo
