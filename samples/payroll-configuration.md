# Payroll Configuration Guide

Fictional sample data for trying out DocuMind.

## 5 Pay runs

### 5.1 Schedule

Salaries are paid monthly on the 25th. When the 25th falls on a weekend or a public holiday, payment is made on the last working day before it. The payroll cut-off for changes is the 15th of each month.

### 5.2 Approvals

Each pay run is prepared by a payroll administrator and must be approved by the finance controller before the bank file is released.

### 5.3 Pay codes

| Code | Description | Multiplier |
|------|-------------|------------|
| REG | Regular hours | 1.0 |
| OT15 | Overtime up to 50 hours per week | 1.5 |
| OT20 | Overtime beyond 50 hours per week | 2.0 |
| PH25 | Hours worked on a public holiday | 2.5 |

## 6 Corrections

A payment error found after the bank file is released is corrected in an off-cycle pay run within 3 working days. Overpayments are recovered over a maximum of 3 pay periods, with the employee's written agreement.
