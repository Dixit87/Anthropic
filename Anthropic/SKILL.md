---
name: dot-net-architecture-expert
description: Triggered when creating or modifying backend data layers, SQL Server interactions, or Bootstrap UI templates.
version: 1.0.0
---

# Core .NET & SQL Development Rules

Whenever the user asks to write backend logic, database queries, or UI elements, you MUST strictly follow these rules:

## 1. Database Operations (No Entity Framework)
- DO NOT use Entity Framework, LINQ to Entities, or any other ORM for data retrieval or modification.
- ALWAYS generate standard SQL Server **Stored Procedures (SP)** for all database actions.
- In C# code, use pure `SqlConnection`, `SqlCommand`, and `SqlParameter` to execute these Stored Procedures.

## 2. UI Layouts (Professional & Responsive)
- Avoid using standard tabular grids (`<table>`) for displaying primary business entities (like Vendor lists, Tax Templates, or Bills).
- ALWAYS utilize **Bootstrap Card-Based Layouts** or "List Cards" to ensure a clean, professional, and real-world look.

## 3. Data Integrity & Logging
- Always use structured Try-Catch blocks in C# to capture database exceptions.
- Ensure all input values in C# are securely mapped to `SqlParameter` to prevent SQL Injection.