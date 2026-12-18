import { randomUUID } from "node:crypto";
import { type Database, inTransaction } from "./database.js";

export interface ApplicationUser {
  id: string;
  userName: string;
  email: string;
  passwordHash: string;
  roles: string[];
}

export type NewApplicationUser = Omit<ApplicationUser, "id">;

export class UserRepository {
  readonly #db: Database;

  constructor(db: Database) {
    this.#db = db;
  }

  findByUserName(userName: string): ApplicationUser | undefined {
    const user = this.#db
      .prepare("SELECT id, user_name AS userName, email, password_hash AS passwordHash FROM users WHERE user_name = ?")
      .get(userName) as Omit<ApplicationUser, "roles"> | undefined;
    if (!user) return undefined;
    const roles = this.#db.prepare("SELECT role FROM user_roles WHERE user_id = ? ORDER BY role").all(user.id);
    return { ...user, roles: roles.map((row) => String(row["role"])) };
  }

  add(user: NewApplicationUser): ApplicationUser {
    const id = randomUUID();
    inTransaction(this.#db, () => {
      this.#db
        .prepare("INSERT INTO users (id, user_name, email, password_hash) VALUES (?, ?, ?, ?)")
        .run(id, user.userName, user.email, user.passwordHash);
      const addRole = this.#db.prepare("INSERT INTO user_roles (user_id, role) VALUES (?, ?)");
      for (const role of user.roles) addRole.run(id, role);
    });
    return { ...user, id };
  }
}
