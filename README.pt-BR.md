# Payments Ledger

[English](README.md) | **Português**

Uma carteira digital construída sobre um ledger de partidas dobradas, com foco em consistência, idempotência e auditoria.

> **Status:** em planejamento. Nada foi implementado ainda; este README descreve o desenho pretendido.

## Problema

O dinheiro precisa circular entre contas sem que um centavo seja perdido, duplicado ou fique sem explicação, mesmo quando requisições são repetidas, chegam ao mesmo tempo ou falham no meio do caminho.

## Desafios de engenharia

- **Consistência:** toda transação soma zero, e os lançamentos nunca são editados nem apagados
- **Idempotência:** repetir uma requisição nunca movimenta o dinheiro duas vezes
- **Concorrência:** transferências simultâneas não podem deixar uma conta negativa
- **Conciliação:** diferenças em relação a um extrato externo são detectadas e explicadas

## Escopo planejado

- **Front-end:** saldos, extratos, transferências e tela de conciliação
- **Back-end:** ledger de partidas dobradas, API idempotente, controle de concorrência, publicação confiável de eventos
- **Infraestrutura:** ambientes separados, gestão de segredos, backup e restauração testados

**Fora do escopo:** dinheiro real, provedores de pagamento reais e conformidade regulatória.

## Stack

| Área | Escolha |
|---|---|
| Front-end | React, TypeScript |
| Back-end | C#, .NET |
| Banco de dados | PostgreSQL |
| Infraestrutura | Docker Compose em uma única VPS, provisionada com Ansible |

## Roadmap

- [ ] Requisitos, arquitetura e primeiros registros de decisão
- [ ] Núcleo do ledger com regras de saldo e testes
- [ ] API de transferências com testes de idempotência e concorrência
- [ ] Aplicação web
- [ ] Conciliação
- [ ] Deploy e simulação de backup e restauração
